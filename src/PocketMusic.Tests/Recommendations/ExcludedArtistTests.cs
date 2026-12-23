using PocketMusic.Core.Library.Data;
using PocketMusic.Core.NetworkTracks;
using PocketMusic.Core.Platform;
using PocketMusic.Core.Playback;
using PocketMusic.Core.Recommendations.Control;
using PocketMusic.Core.Recommendations.Editions;
using PocketMusic.Core.Recommendations.Graph;
using PocketMusic.Core.Search.Text;
using PocketMusic.Core.Sources;

namespace PocketMusic.Tests.Recommendations;

/// <summary>
/// The app offers nothing of an excluded artist, whatever name the artist stands under, and passes over what it has offered already.
/// </summary>
public sealed class ExcludedArtistTests
{
    // A track of the pool whose copy names more than the artist it was found for.
    private static Task<long> JointAsync(TasteRig rig, string id, string title, params string[] artists) => rig.Library.Writer.ExecuteAsync(c =>
    {
        NetworkTrackTable.Add(c, new PoolTrack(new RawResult(RawKind.Track, "YouTubeMusic", id, title, artists, null, 200_000, 1), title, artists[0], "original", []),
            NetworkTrackTable.ArtistNum(c, artists[0], null), rig.Now.ToUnixTimeMilliseconds());
        return -c.Scalar<long>("SELECT num FROM network_track WHERE id = @id", ("@id", "YouTubeMusic:" + id));
    });

    private static async Task ExcludeAsync(TasteRig rig, string artist, string? mbid = null) => await rig.Reactions.NeverArtistAsync(artist, mbid, null, "test");

    private static long[] Excluded(TasteRig rig) => [.. rig.Library.Read(ExcludedArtists.Tracks).Keys];

    private static Task JoinAsync(TasteRig rig, long artist, string name) => rig.Library.Writer.ExecuteAsync(c => c.Execute(
        "INSERT INTO artist_name (name_norm, artist_id, name, basis, translit_key, joined_at) VALUES (@norm, @id, @name, 'alias', '', 5)",
        ("@norm", TextNormalizer.Normalize(name)), ("@id", artist), ("@name", name)));

    [Test]
    public async Task ATrackCountsWhereverItsCreditNamesTheArtist()
    {
        await using var rig = await TasteRig.CreateAsync();
        var own = await rig.TrackAsync("Своя", "Лишний");
        var guest = await rig.TrackAsync("В гостях", "Первый", guest: "Лишний");
        var other = await rig.TrackAsync("Другая", "Первый");
        var network = await rig.NetworkTrackAsync("Из сети", "Лишний");
        var second = await JointAsync(rig, "second", "Вместе", "Второй", "Лишний");
        var featured = await JointAsync(rig, "featured", "Песня (feat. Лишний)", "Третий");
        var written = await JointAsync(rig, "written", "Ещё", "Четвёртый & Лишний");
        var alike = await JointAsync(rig, "alike", "Лишний день", "Пятый");
        Assert.That(Excluded(rig), Is.Empty);

        await ExcludeAsync(rig, "Лишний");

        Assert.That(Excluded(rig), Is.EquivalentTo(new[] { own, guest, network, second, featured, written }));
        Assert.That(await rig.Reactions.WithoutDislikedAsync([own, other, network, alike]), Is.EqualTo(new[] { other, alike }));
    }

    [Test]
    public async Task APartOfTheNameOfAGroupIsNotTheArtist()
    {
        await using var rig = await TasteRig.CreateAsync();
        await rig.ArtistAsync("Earth, Wind & Fire", ArtistGraphTests.Mbid(1));
        var group = await rig.NetworkTrackAsync("September", "Earth, Wind & Fire", mbid: ArtistGraphTests.Mbid(1));
        var fire = await rig.NetworkTrackAsync("Flame", "Fire");

        await ExcludeAsync(rig, "Fire");

        Assert.That(Excluded(rig), Is.EqualTo(new[] { fire }).And.None.EqualTo(group));
    }

    [Test]
    public async Task ANameTheOwnerJoinedIsTheArtistAndANamesakeIsNot([Values] bool joined)
    {
        await using var rig = await TasteRig.CreateAsync();
        var artist = await rig.ArtistAsync("Лишний", ArtistGraphTests.Mbid(1));
        if (joined)
        {
            await JoinAsync(rig, artist, "Lishniy");
        }

        var other = await JointAsync(rig, "a", "Песня", "Lishniy");
        await rig.Library.Writer.ExecuteAsync(c => c.Execute("UPDATE network_artist SET mbid = @mbid", ("@mbid", ArtistGraphTests.Mbid(2))));

        await rig.Reactions.NeverArtistAsync("Лишний", null, artist, "test");
        Assert.That(Excluded(rig), Is.EqualTo(joined ? new[] { other } : []));
        Assert.That((await rig.Reactions.ArtistNeverAsync("Lishniy", ArtistGraphTests.Mbid(2), null))?.Id, Is.EqualTo(joined ? artist : (long?)null), "the page of the other name takes it back");

        // The other way round: said at the second name.
        await rig.Library.Writer.ExecuteAsync(c => c.Execute("DELETE FROM feedback"));
        await rig.Reactions.NeverArtistAsync("Lishniy", ArtistGraphTests.Mbid(2), null, "test");
        Assert.That(rig.Library.Count($"SELECT count(*) FROM feedback WHERE target_id = {artist}"), Is.EqualTo(joined ? 1 : 0));
    }

    [Test]
    public async Task TheMenuKnowsWhomToExcludeAndWhomToReturn()
    {
        await using var rig = await TasteRig.CreateAsync();
        var track = await rig.TrackAsync("Своя", "Первый", guest: "Лишний");
        var network = await JointAsync(rig, "a", "Вместе", "Чужой", "Лишний", "Гость");
        await ExcludeAsync(rig, "Лишний");

        var targets = (await rig.Reactions.TargetsAsync(track))!;
        Assert.That((targets.Allowed.Single().Name, targets.Excluded.Single().Name), Is.EqualTo(("Первый", "Лишний")));
        targets = (await rig.Reactions.TargetsAsync(network))!;
        Assert.That(targets.Allowed.Select(a => a.Name), Is.EqualTo(new[] { "Чужой", "Гость" }));
        Assert.That(targets.Excluded.Single().Name, Is.EqualTo("Лишний"));

        // A guest known by the name alone gets a number with the exclusion.
        var receipt = await rig.Reactions.NeverAsync(targets.Allowed[1], "menu", network);
        Assert.That(receipt.Target!.Id, Is.Negative);
        Assert.That((await rig.Reactions.TargetsAsync(network))!.Excluded.Select(a => a.Name), Is.EquivalentTo(new[] { "Лишний", "Гость" }));

        foreach (var artist in (await rig.Reactions.TargetsAsync(network))!.Excluded)
        {
            await rig.Reactions.AllowAsync(artist);
        }

        Assert.That((await rig.Reactions.TargetsAsync(network))!.Allowed, Has.Count.EqualTo(3));
        Assert.That(Excluded(rig), Is.Empty);
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task AnEditionThatIsOutKeepsTheRowsMarkedAndALaterOneHasNone(bool before)
    {
        await using var rig = await EditionRig.CreateAsync();
        var own = await rig.Taste.TrackAsync("Своя", "Лишний");
        var other = await rig.Taste.TrackAsync("Другая", "Первый");
        var network = await rig.Taste.NetworkTrackAsync("Из сети", "Лишний", id: "abc");
        var now = rig.Taste.Now.ToUnixTimeMilliseconds();
        await rig.Writer.ExecuteAsync(c => c.Execute(
            """
            INSERT INTO generated_issue (id, generator, slot, issue_date, visible_from, visible_utc, state, created_at) VALUES (1, 'mix', 1, '2026-03-01', '2026-03-01T04:00', @out, 'ready', 5);
            INSERT INTO generated_issue_item (issue_id, pos, track_id, recording_id) VALUES (1, 0, @own, 1), (1, 1, @other, 2);
            INSERT INTO generated_issue_item (issue_id, pos, network_track_id, recording_id, network_json) VALUES (1, 2, 'YouTubeMusic:abc', -1, '{"Artist":"Лишний","Title":"Из сети","DurationMs":1}');
            """, ("@out", before ? now + 1 : now - 1), ("@own", own), ("@other", other)));

        await ExcludeAsync(rig.Taste, "Лишний");

        var rows = (await rig.Store.OpenAsync(1))!.Rows;
        Assert.That(rows.Select(r => (r.Title, r.Excluded, r.PassedOver)), Is.EqualTo(before ? new[] { ("Другая", false, false) }
            : new[] { ("Своя", true, true), ("Другая", false, false), ("Из сети", true, true) }));

        var library = rig.Taste.Library;
        var catalogue = new LibraryPlaybackCatalogue(library.Database, library.Storage, library.Scanner, new LocalFileSystem());
        Assert.That(catalogue.DislikedTracks(), Is.EquivalentTo(new[] { own, network }));
        Assert.That(catalogue.TracksOfExcludedArtists(), Is.EquivalentTo(new[] { own, network }));
        Assert.That(catalogue.GetTracks([network])[network].IsRefused, Is.False, "a press on its row plays it");
    }

    [Test]
    public async Task TheRadioHasNoJointTrackOfTheArtistAndTheShelvesDoNotNameTheArtist()
    {
        await using var rig = await TasteRig.CreateAsync();
        foreach (var artist in new[] { "Первый", "Лишний" })
        {
            for (var i = 0; i < 4; i++)
            {
                await rig.ListenAsync(await rig.TrackAsync($"{artist} {i}", artist, ["рок"]), ago: TimeSpan.FromDays(9));
            }
        }

        await rig.Settings.SetAsync(RecommendationSettings.Novelty, 100);
        var joint = await JointAsync(rig, "joint", "Вместе", "Второй", "Лишний");
        var plain = await JointAsync(rig, "plain", "Один", "Третий");
        await ArtistGraphTests.EdgeAsync(rig, new ArtistEdge(ArtistGraph.Node(await rig.ArtistAsync("Первый"), null), ArtistGraph.Node(await rig.ArtistAsync("Лишний"), null), ArtistEdgeKind.Label, 0.5));
        Assert.That(await rig.RadioAsync(), Does.Contain(joint).And.Contain(plain));
        Assert.That((await rig.Affinities.RadioArtistsAsync()).Select(a => a.Name), Does.Contain("Лишний"));
        Assert.That((await rig.Graph.SimilarAsync(await rig.ArtistAsync("Первый"))).Select(a => a.Name), Is.EqualTo(new[] { "Лишний" }));

        await ExcludeAsync(rig, "Лишний");

        var radio = await rig.RadioAsync();
        Assert.That(radio, Does.Contain(plain).And.None.EqualTo(joint));
        Assert.That(radio.Intersect(Excluded(rig)), Is.Empty);
        Assert.That((await rig.Affinities.RadioArtistsAsync()).Select(a => a.Name), Is.EqualTo(new[] { "Первый" }));
        Assert.That(await rig.Graph.SimilarAsync(await rig.ArtistAsync("Первый")), Is.Empty);
    }

    [Test]
    public void AnOfferIsExcludedByItsArtistOrByItsCopy()
    {
        var copy = new RawResult(RawKind.Track, "SoundCloud", "1", "Песня (feat. Лишний)", ["Сосед"], null, null, 1);
        Assert.That(ExcludedArtists.NamesOf(copy, "Сосед"), Is.EqualTo(new[] { "Лишний" }));
        Assert.That(new ExcludedArtists().Has(new ReleaseOffer(0, "bandcamp:1", "Сосед", "Альбом") { Copy = copy }), Is.False);
    }

    [Test]
    public async Task AnotherCopyOfADislikedSongIsNotOfferedAndAnotherVersionIs([Values] bool gone)
    {
        await using var rig = await TasteRig.CreateAsync();
        await rig.Settings.SetAsync(RecommendationSettings.Novelty, 100);
        for (var i = 0; i < 4; i++)
        {
            await rig.ListenAsync(await rig.TrackAsync("Рок " + i, "Первый", ["рок"]), ago: TimeSpan.FromDays(9));
        }

        var disliked = await rig.NetworkTrackAsync("Песня", "Чужой", id: "first");
        var longer = await rig.NetworkTrackAsync("Песня", "Чужой", id: "second", durationMs: 212_000);
        var file = await rig.TrackAsync("Песня (feat. Гость)", "Чужой", durationMs: 206_000);
        var live = await rig.TrackAsync("Песня", "Чужой", version: "live");
        var cover = await rig.TrackAsync("Песня", "Другой");
        var another = await rig.TrackAsync("Песня", "Чужой", durationMs: 400_000);

        await rig.Reactions.ReactAsync(disliked, TasteReaction.LessLike, "my_radio");
        if (gone)
        {
            await rig.Library.Writer.ExecuteAsync(c => c.Execute("UPDATE network_track SET pooled = 0 WHERE id = 'YouTubeMusic:first'"));
        }

        var radio = await rig.RadioAsync(200);
        Assert.That(radio, Has.None.EqualTo(disliked).And.None.EqualTo(longer).And.None.EqualTo(file));
        Assert.That(radio, Does.Contain(live).And.Contain(cover).And.Contain(another), "a live take, a cover and a song twice as long are others");

        await rig.LikeAsync(file);
        Assert.That(await rig.RadioAsync(200), Does.Contain(file), "the ♥ on a copy speaks for that copy");
    }
}
