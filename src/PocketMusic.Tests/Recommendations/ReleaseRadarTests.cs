using Microsoft.Extensions.Logging.Abstractions;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Metadata.ListenBrainz;
using PocketMusic.Core.Metadata.Outbound;
using PocketMusic.Core.Recommendations.Editions;
using PocketMusic.Core.Recommendations.Explanations;
using PocketMusic.Core.Recommendations.Graph;
using PocketMusic.Tests.Metadata;
using PocketMusic.Tests.Worker;

namespace PocketMusic.Tests.Recommendations;

/// <summary>
/// «Радар релизов»: the subscriptions, the common feed read on the phone, and what came into the collection this week.
/// </summary>
[TestFixture(false)]
[TestFixture(true)]
public sealed class ReleaseRadarTests(bool worker)
{
    private readonly ComparedWorker? _worker = worker ? new ComparedWorker() : null;

    [OneTimeTearDown]
    public void EndTheWorker() => _worker?.Dispose();

    // The clock stands on 1 March 2026.
    private const string Fresh = "2026-02-20";

    [Test]
    public async Task ANewReleaseOfASubscriptionStandsFirstWithItsReason()
    {
        await using var rig = await EditionRig.CreateAsync(_worker);
        var artist = await FollowedAsync(rig, "Подписка", 1);
        await ReleasedAsync(rig, artist, "group-1", "Альбом", Fresh);
        await ReleasedAsync(rig, artist, "group-2", "Старый", "2026-01-10");

        var row = (await rig.MakeAsync(EditionCatalog.ReleaseRadar))!.Rows.Single();

        Assert.That((row.TrackId, row.Title, row.Artist, row.Playable), Is.EqualTo(((long?)null, "Альбом", "Подписка", false)), "a release of more than two weeks ago is no news");
        Assert.That(row.Reason, Is.EqualTo(new Explanation(ExplanationKind.NewRelease, "Подписка", "Подписка")));
        Assert.That(row.Offer!.ReleaseGroup, Is.EqualTo("group-1"));
    }

    [Test]
    public async Task AReleaseThatIsDownloadedStandsWithOneOrTwoOfItsTracks()
    {
        await using var rig = await EditionRig.CreateAsync(_worker);
        var artist = await FollowedAsync(rig, "Подписка", 1);
        await ReleasedAsync(rig, artist, "group-1", "Альбом", Fresh);
        var edition = (await rig.MakeAsync(EditionCatalog.ReleaseRadar))!;
        Assert.That(edition.Rows.Single().Offer, Is.Not.Null);

        var release = await rig.Taste.ReleaseAsync("Альбом", "Подписка");
        var tracks = new List<long>();
        for (var i = 0; i < 8; i++)
        {
            tracks.Add(await rig.Taste.TrackAsync("Трек " + i, "Подписка", release: release));
        }

        // Something of this name is in the collection, but it is not the edition the row stands for.
        Assert.That((await rig.Store.OpenAsync(edition.Id))!.Rows.Single().Offer, Is.Not.Null);
        await rig.Store.MarkOwnedAsync(edition.Rows.Single().Offer!.Id, tracks[0]);
        var row = (await rig.Store.OpenAsync(edition.Id))!.Rows.Single();
        Assert.That((row.TrackId, row.Playable), Is.EqualTo(((long?)tracks[0], true)), "the row of the edition became a usual one");
        Assert.That(row.Reason!.Kind, Is.EqualTo(ExplanationKind.NewRelease));

        // The release of another subscription keeps the two tracks apart.
        await ReleasedAsync(rig, await FollowedAsync(rig, "Вторая", 2), "group-3", "Сингл", Fresh);
        rig.At(3, 6, 12);
        var next = (await rig.MakeAsync(EditionCatalog.ReleaseRadar))!;
        Assert.That(next.Rows.Select(r => r.Artist), Is.EqualTo(new[] { "Подписка", "Вторая", "Подписка" }));
        Assert.That(EditionRig.Tracks(next), Has.Length.EqualTo(2).And.All.Matches<long>(tracks.Contains), "two tracks of an album");
    }

    [Test]
    public async Task TheFeedGivesTheReleasesOfLovedArtistsAndTheirNeighboursOnly()
    {
        await using var rig = await EditionRig.CreateAsync(_worker);
        await rig.Taste.ArtistAsync("Любимый", ArtistGraphTests.Mbid(1));
        await rig.Taste.ArtistAsync("Случайный", ArtistGraphTests.Mbid(2));
        await rig.ArtistAsync("Любимый", 3, listens: 6);
        await rig.ArtistAsync("Случайный", 1);
        await ArtistGraphTests.EdgeAsync(rig.Taste, new ArtistEdge(ArtistGraph.Node(ArtistGraphTests.Mbid(1)), ArtistGraph.Node(ArtistGraphTests.Mbid(9)), ArtistEdgeKind.Similar, 0.9));
        await FeedAsync(rig, (1, "Любимый", "Сингл"), (2, "Случайный", "Мимо"), (9, "Сосед", "Новинка"));

        var offers = (await rig.MakeAsync(EditionCatalog.ReleaseRadar))!.Rows.Where(r => r.Offer is not null).ToArray();

        Assert.That(offers.Select(r => (r.Title, r.Reason!.Kind)), Is.EqualTo(new[] { ("Сингл", ExplanationKind.NewByFavorite), ("Новинка", ExplanationKind.NewBySimilar) }));
        Assert.That(offers[1].Reason!.Subject, Is.EqualTo("Любимый"), "similar to whom");
    }

    [Test]
    public async Task AnArtistExcludedFromThePageOfTheNetworkHasNoNewsInTheRadar()
    {
        await using var rig = await EditionRig.CreateAsync(_worker);
        await rig.Taste.ArtistAsync("Любимый", ArtistGraphTests.Mbid(1));
        await rig.ArtistAsync("Любимый", 3, listens: 6);
        foreach (var neighbour in new[] { 7, 8, 9 })
        {
            await ArtistGraphTests.EdgeAsync(rig.Taste,
                new ArtistEdge(ArtistGraph.Node(ArtistGraphTests.Mbid(1)), ArtistGraph.Node(ArtistGraphTests.Mbid(neighbour)), ArtistEdgeKind.Similar, 0.9));
        }

        await FeedAsync(rig, (7, "Сосед", "Однофамилец"), (8, "Сосед", "Мимо"), (9, "Другой", "Тоже мимо"));
        await rig.Taste.Reactions.NeverArtistAsync("Сосед", ArtistGraphTests.Mbid(8), null, "artist_page");
        await rig.Taste.Reactions.NeverArtistAsync("Другой", null, null, "artist_page");

        var offers = (await rig.MakeAsync(EditionCatalog.ReleaseRadar))!.Rows.Where(r => r.Offer is not null);

        Assert.That(offers.Select(r => r.Title), Is.EqualTo(new[] { "Однофамилец" }), "another artist of the same name is not excluded");
    }

    [Test]
    public async Task AnArtistExcludedFromThePageOfTheNetworkStaysOutWhenItIsFollowedWithoutTracks()
    {
        await using var rig = await EditionRig.CreateAsync(_worker);
        await rig.ArtistAsync("Любимый", 3, listens: 6);
        await rig.Taste.Reactions.NeverArtistAsync("Сосед", ArtistGraphTests.Mbid(8), null, "artist_page");
        foreach (var (name, mbid) in new[] { ("Сосед", 8), ("Другой", 9) })
        {
            // A subscription from the page of the network makes an artist without tracks.
            var artist = await rig.Taste.ArtistAsync(name, ArtistGraphTests.Mbid(mbid));
            await rig.Writer.ExecuteAsync(c => c.Execute("UPDATE artist SET followed = 1 WHERE id = @id", ("@id", artist)));
            await ReleasedAsync(rig, artist, "group-" + mbid, "Альбом " + mbid, Fresh);
        }

        Assert.That(rig.Count("SELECT count(*) FROM network_artist WHERE never_at IS NOT NULL AND artist_id IS NULL"), Is.EqualTo(1));
        var offers = (await rig.MakeAsync(EditionCatalog.ReleaseRadar))!.Rows.Where(r => r.Offer is not null);

        Assert.That(offers.Select(r => r.Title), Is.EqualTo(new[] { "Альбом 9" }));
    }

    [Test]
    public async Task AJointReleaseWithAnExcludedArtistStaysOutWhoeverElseMadeIt([Values] bool ofTheLibrary)
    {
        await using var rig = await EditionRig.CreateAsync(_worker);
        var artist = await FollowedAsync(rig, "Подписка", 1);
        await ReleasedAsync(rig, artist, "joint", "Вместе", Fresh);
        await ReleasedAsync(rig, artist, "alone", "Один", Fresh);
        var own = ofTheLibrary ? await FollowedAsync(rig, "Лишний", 8) : (long?)null;
        await rig.Taste.Reactions.NeverArtistAsync("Лишний", ArtistGraphTests.Mbid(8), own, "artist_page");
        await rig.Writer.ExecuteAsync(c =>
        {
            foreach (var mbid in new[] { 1, 8 })
            {
                c.Execute("INSERT INTO fresh_release VALUES ('joint', @mbid, 'Подписка и Лишний', 'Вместе', @date, 'Single')", ("@mbid", ArtistGraphTests.Mbid(mbid)), ("@date", Fresh));
            }
        });

        var offers = (await rig.MakeAsync(EditionCatalog.ReleaseRadar))!.Rows.Where(r => r.Offer is not null);

        Assert.That(offers.Select(r => r.Title), Is.EqualTo(new[] { "Один" }));
    }

    [Test]
    public async Task AJointReleaseTwoSubscriptionsFoundStaysOutWhenOneOfThemIsExcluded([Values] bool ofTheLibrary)
    {
        await using var rig = await EditionRig.CreateAsync(_worker);
        var artist = await FollowedAsync(rig, "Подписка", 1);
        if (!ofTheLibrary)
        {
            await rig.Taste.Reactions.NeverArtistAsync("Лишний", ArtistGraphTests.Mbid(8), null, "artist_page");
        }

        // The common feed knows nothing of the release.
        var other = await rig.Taste.ArtistAsync("Лишний", ArtistGraphTests.Mbid(8));
        await rig.Writer.ExecuteAsync(c => c.Execute("UPDATE artist SET followed = 1 WHERE id = @id", ("@id", other)));
        if (ofTheLibrary)
        {
            await rig.Taste.Reactions.NeverArtistAsync("Лишний", ArtistGraphTests.Mbid(8), other, "artist_page");
        }

        await ReleasedAsync(rig, artist, "joint", "Вместе", Fresh);
        await ReleasedAsync(rig, other, "joint", "Вместе", Fresh);
        await ReleasedAsync(rig, artist, "alone", "Один", Fresh);

        var offers = (await rig.MakeAsync(EditionCatalog.ReleaseRadar))!.Rows.Where(r => r.Offer is not null);

        Assert.That(offers.Select(r => r.Title), Is.EqualTo(new[] { "Один" }));
    }

    [Test]
    public async Task AJointReleaseWithAnExcludedArtistDoesNotComeBackAsAnAlbumAddedThisWeek([Values] bool byItsGroup)
    {
        await using var rig = await EditionRig.CreateAsync(_worker);
        var artist = await rig.Taste.ArtistAsync("Любимый", ArtistGraphTests.Mbid(1));
        await rig.Taste.Reactions.NeverArtistAsync("Лишний", ArtistGraphTests.Mbid(8), null, "artist_page");
        var (joint, alone) = (await rig.Taste.ReleaseAsync("Вместе", "Любимый"), await rig.Taste.ReleaseAsync("Один", "Любимый"));

        // The track names only the artist the owner likes. The release is found by its group, or by its title when the files do not know the group.
        await rig.Taste.TrackAsync("Общая", "Любимый", release: joint);
        await rig.Taste.TrackAsync("Своя", "Любимый", release: alone);
        await rig.Writer.ExecuteAsync(c =>
        {
            c.Execute("UPDATE track SET added_at = @now", ("@now", rig.Taste.Now.ToUnixTimeMilliseconds()));
            foreach (var mbid in new[] { 1, 8 })
            {
                c.Execute("INSERT INTO fresh_release VALUES ('joint', @mbid, 'Любимый и Лишний', @title, @date, 'Album')",
                    ("@mbid", ArtistGraphTests.Mbid(mbid)), ("@title", byItsGroup ? "Другое издание" : "Вместе"), ("@date", Fresh));
            }

            if (byItsGroup)
            {
                var group = c.Insert("INSERT INTO release_group (mbid, title, artist_id) VALUES ('joint', 'Вместе', @artist)", ("@artist", artist));
                c.Execute("UPDATE release SET release_group_id = @group WHERE id = @id", ("@group", group), ("@id", joint));
            }
        });

        Assert.That((await rig.MakeAsync(EditionCatalog.ReleaseRadar))!.Rows.Select(r => r.Title), Is.EqualTo(new[] { "Своя" }));
    }

    [Test]
    public async Task WhatWasAddedThisWeekStandsInTheRadarAndNothingNewLeavesAHint()
    {
        await using var rig = await EditionRig.CreateAsync(_worker);
        var old = await rig.Taste.TrackAsync("Давняя", "А");
        await rig.Service.RunDueAsync(ahead: true);
        Assert.That((await rig.Store.StateAsync(EditionCatalog.ReleaseRadar, 0)).Hint, Is.EqualTo(EditionHint.NoReleases));

        rig.At(3, 5, 12);
        var added = await rig.Taste.TrackAsync("Новая", "Б");
        await rig.Writer.ExecuteAsync(c => c.Execute("UPDATE track SET added_at = @now WHERE id = @id", ("@now", rig.Taste.Now.ToUnixTimeMilliseconds()), ("@id", added)));
        rig.At(3, 6, 6);
        var edition = (await rig.MakeAsync(EditionCatalog.ReleaseRadar))!;
        Assert.That(EditionRig.Tracks(edition), Is.EqualTo(new[] { added }).And.None.EqualTo(old));
        Assert.That(edition.Rows[0].Reason!.Kind, Is.EqualTo(ExplanationKind.AddedLately));
    }

    [Test]
    public void TheFeedIsReadWithoutBrokenRows()
    {
        var releases = ListenBrainzClient.ParseFresh(Feed(
            """{"release_group_mbid":"g1","release_name":"Один","artist_credit_name":"А","release_date":"2026-02-20","artist_mbids":["m1"],"release_group_primary_type":"Single"}""",
            """{"release_group_mbid":"g1","release_name":"Один (делюкс)","artist_credit_name":"А","release_date":"2026-02-21","artist_mbids":["m1"]}""",
            """{"release_group_mbid":null,"release_name":"Без группы","artist_credit_name":"А","release_date":"2026-02-20","artist_mbids":["m1"]}""",
            "7"));

        Assert.That(releases.Select(r => (r.ReleaseGroup, r.Title, r.Date, r.Type)), Is.EqualTo(new[] { ("g1", "Один", "2026-02-20", "Single") }));
        Assert.That(() => ListenBrainzClient.ParseFresh("[]"), Throws.InstanceOf<System.Text.Json.JsonException>());
    }

    [Test]
    public async Task TheFeedIsAskedOnceADayWithoutAnythingOfTheOwnerAndKeepsOnlyKnownArtists()
    {
        await using var rig = await MetadataRig.CreateAsync();
        await rig.Library.Writer.ExecuteAsync(c =>
        {
            c.Execute("INSERT INTO artist (id, mbid, name, name_norm, sort_name) VALUES (1, 'known', 'Свой', 'свой', 'Свой')");
            ArtistGraphStore.Write(c, [new ArtistEdge("mbid:known", "mbid:near", ArtistEdgeKind.Similar, 1)], 1);
            c.Execute("INSERT INTO network_artist (name, key, mbid, never_at) VALUES ('Лишний', 'лишний', 'refused', 1)");
        });
        rig.Network.Json(u => u.AbsolutePath == ListenBrainzClient.FreshPath, Feed(
            """{"release_group_mbid":"g1","release_name":"Один","artist_credit_name":"Свой","release_date":"2026-02-20","artist_mbids":["known"]}""",
            """{"release_group_mbid":"g2","release_name":"Два","artist_credit_name":"Сосед","release_date":"2026-02-20","artist_mbids":["near","refused"]}""",
            """{"release_group_mbid":"g3","release_name":"Три","artist_credit_name":"Чужой","release_date":"2026-02-20","artist_mbids":["stranger"]}""",
            """{"release_group_mbid":"g4","release_name":"Сборник","artist_credit_name":"Свой","release_date":"2026-02-20","artist_mbids":["known"],"release_group_secondary_type":"Compilation"}"""));
        var feed = new FreshReleases(rig.Library.Writer, new ListenBrainzClient(rig.Http, rig.Cache, rig.Agent, rig.Library.Time, NullLogger<ListenBrainzClient>.Instance), rig.Services,
            rig.Library.Time, NullLogger<FreshReleases>.Instance, rig.Playing);

        Assert.That(await feed.RunAsync(default), Is.EqualTo(GraphRefreshOutcome.Done));
        Assert.That(await feed.RunAsync(default), Is.EqualTo(GraphRefreshOutcome.Done));

        var request = rig.Network.Requests.Single();
        Assert.That(request.Uri.ToString(), Is.EqualTo("https://api.listenbrainz.org/1/explore/fresh-releases/?days=14&past=true&future=false&sort=release_date"), "the same request for everybody");
        Assert.That(rig.Library.Read(c => c.Query("SELECT release_group FROM fresh_release ORDER BY 1", r => r.GetString(0))), Is.EqualTo(new[] { "g1", "g2", "g2" }),
            "the radar learns who else made a release from the row of the excluded artist");
        Assert.That((await rig.Journal.ReadAsync()).Select(e => e.Operation), Is.EqualTo(new OutboundOperation?[] { OutboundOperation.NewReleases }));

        rig.Library.Time.Advance(TimeSpan.FromDays(1));
        rig.Services.SetNewReleasesEnabled(false);
        Assert.That(await feed.RunAsync(default), Is.EqualTo(GraphRefreshOutcome.Disabled));
        rig.Services.SetNewReleasesEnabled(true);
        rig.Wifi = false;
        Assert.That(await feed.RunAsync(default), Is.EqualTo(GraphRefreshOutcome.Deferred));
        Assert.That(rig.Network.Requests, Has.Count.EqualTo(1));
    }

    [Test]
    public async Task ARadarMadeBeforeTheFeedOfItsDayIsMadeAgainWhenTheFeedComesBeforeSix()
    {
        await using var rig = await EditionRig.CreateAsync(_worker);
        await rig.Taste.ArtistAsync("Любимый", ArtistGraphTests.Mbid(1));
        await rig.ArtistAsync("Любимый", 3, listens: 6);
        await FeedAsync(rig, (1, "Любимый", "Сингл"));
        await ArrivedAsync(rig);

        // Friday night: the feed of yesterday is all there is when the charger starts the work.
        rig.At(3, 6, 3, 10);
        await rig.Service.RunDueAsync(ahead: true);
        Assert.That(await rig.Service.RefreshProvisionalAsync(), Is.False, "nothing came yet");
        await rig.Writer.ExecuteAsync(c => c.Execute("DELETE FROM fresh_release"));
        await FeedAsync(rig, (1, "Любимый", "Пятничный альбом"));
        rig.At(3, 6, 3, 40);
        await ArrivedAsync(rig);
        Assert.That(await rig.Service.RefreshProvisionalAsync(), Is.True);
        Assert.That(await rig.Service.RefreshProvisionalAsync(), Is.False, "once: now it is final");

        rig.At(3, 6, 6);
        var edition = (await rig.ShownAsync(EditionCatalog.ReleaseRadar))!;
        Assert.That(edition.Rows.Single().Title, Is.EqualTo("Пятничный альбом"));
        Assert.That(rig.Count("SELECT count(*) FROM generated_issue WHERE generator = 'release_radar' AND issue_date = '2026-03-06'"), Is.EqualTo(1));
    }

    [Test]
    public async Task ARadarThatIsOutDoesNotChangeWhenTheFeedComesLate()
    {
        await using var rig = await EditionRig.CreateAsync(_worker);
        await rig.Taste.ArtistAsync("Любимый", ArtistGraphTests.Mbid(1));
        await rig.ArtistAsync("Любимый", 3, listens: 6);
        await FeedAsync(rig, (1, "Любимый", "Сингл"));
        rig.At(3, 6, 3, 10);
        await rig.Service.RunDueAsync(ahead: true);

        rig.At(3, 6, 6, 1);
        await ArrivedAsync(rig);
        Assert.That(await rig.Service.RefreshProvisionalAsync(), Is.False);
        Assert.That((await rig.ShownAsync(EditionCatalog.ReleaseRadar))!.Rows.Single().Title, Is.EqualTo("Сингл"), "the data of the last feed, on time");
    }

    [Test]
    public async Task InTheNightOfTheRadarTheFeedOfYesterdayIsNotEnough()
    {
        await using var rig = await MetadataRig.CreateAsync();
        rig.Network.Json(u => u.AbsolutePath == ListenBrainzClient.FreshPath, Feed());
        var feed = new FreshReleases(rig.Library.Writer, new ListenBrainzClient(rig.Http, rig.Cache, rig.Agent, rig.Library.Time, NullLogger<ListenBrainzClient>.Instance), rig.Services,
            rig.Library.Time, NullLogger<FreshReleases>.Instance, rig.Playing);

        // The clock moves forward to Thursday evening, then to three on Friday.
        var now = rig.Library.Time.GetLocalNow();
        var thursday = now.Date.AddDays(((int)DayOfWeek.Thursday - (int)now.DayOfWeek + 7) % 7 + 7).AddHours(18);
        rig.Library.Time.Advance(thursday - now.DateTime);
        await feed.RunAsync(default);
        rig.Library.Time.Advance(TimeSpan.FromHours(8));
        await feed.RunAsync(default);
        Assert.That(rig.Network.Requests, Has.Count.EqualTo(1), "two o'clock: the radar is not being made yet");
        rig.Library.Time.Advance(TimeSpan.FromHours(1));
        await feed.RunAsync(default);
        await feed.RunAsync(default);

        Assert.That(rig.Network.Requests, Has.Count.EqualTo(2));
    }

    [Test]
    public async Task AReleaseTheOwnerRefusedDoesNotComeBack()
    {
        await using var rig = await EditionRig.CreateAsync(_worker);
        var artist = await FollowedAsync(rig, "Подписка", 1);
        await ReleasedAsync(rig, artist, "group-1", "Альбом", "2026-02-27");
        var offer = (await rig.MakeAsync(EditionCatalog.ReleaseRadar))!.Rows.Single().Offer!;
        await rig.Store.MarkOfferAsync(offer.Id, OfferStatus.Dismissed);
        await ReleasedAsync(rig, artist, "group-2", "Сингл", "2026-03-01");

        rig.At(3, 6, 12);

        Assert.That((await rig.MakeAsync(EditionCatalog.ReleaseRadar))!.Rows.Select(r => r.Title), Is.EqualTo(new[] { "Сингл" }));
    }

    private static Task ArrivedAsync(EditionRig rig) => rig.Writer.ExecuteAsync(c =>
        PocketMusic.Core.Metadata.MetadataCache.Put(c, FreshReleases.CacheProvider, "feed", string.Empty, TimeSpan.FromHours(20), rig.Taste.Now));

    private static string Feed(params string[] releases) => $$$"""{"payload":{"releases":[{{{string.Join(',', releases)}}}]}}""";

    private static Task FeedAsync(EditionRig rig, params (int Mbid, string Artist, string Title)[] releases) => rig.Writer.ExecuteAsync(c =>
    {
        foreach (var (mbid, artist, title) in releases)
        {
            c.Execute("INSERT INTO fresh_release VALUES (@group, @mbid, @artist, @title, @date, 'Single')",
                ("@group", "feed-" + mbid), ("@mbid", ArtistGraphTests.Mbid(mbid)), ("@artist", artist), ("@title", title), ("@date", Fresh));
        }
    });

    private static async Task<long> FollowedAsync(EditionRig rig, string name, int mbid)
    {
        var artist = await rig.Taste.ArtistAsync(name, ArtistGraphTests.Mbid(mbid));
        await rig.Taste.TrackAsync("Ранняя", name);
        await rig.Writer.ExecuteAsync(c => c.Execute("UPDATE artist SET followed = 1 WHERE id = @id", ("@id", artist)));
        return artist;
    }

    private static Task ReleasedAsync(EditionRig rig, long artist, string key, string title, string date) => rig.Writer.ExecuteAsync(c => c.Execute(
        "INSERT INTO follow_release (artist_id, release_key, title, first_release_date, is_new, found_at) VALUES (@artist, @key, @title, @date, 1, 1)",
        ("@artist", artist), ("@key", key), ("@title", title), ("@date", date)));
}
