using Microsoft.Data.Sqlite;
using PocketMusic.Core.DataSafety;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Library.Ui;
using PocketMusic.Core.Recommendations.Control;
using PocketMusic.Core.Recommendations.Editions;
using PocketMusic.Core.Recommendations.Evaluation;
using PocketMusic.Core.Recommendations.Explanations;
using PocketMusic.Tests.Worker;

namespace PocketMusic.Tests.Recommendations;

/// <summary>
/// When an edition comes out, what is shown until then, and how it is kept.
/// </summary>
[TestFixture(false)]
[TestFixture(true)]
public sealed class EditionStoreTests(bool worker)
{
    private readonly ComparedWorker? _worker = worker ? new ComparedWorker() : null;

    [OneTimeTearDown]
    public void EndTheWorker() => _worker?.Dispose();

    [SetUICulture("ru-RU")]
    public Task LegacyRussianMixSubtitlesUseTheSavedArtistOrderWhenReadFromTheDatabase() => LegacyMixSubtitles(" и ");

    [Test]
    [SetUICulture("en-US")]
    public Task LegacyEnglishMixSubtitlesUseTheSavedArtistOrderWhenReadFromTheDatabase() => LegacyMixSubtitles(" and ");

    private async Task LegacyMixSubtitles(string conjunction)
    {
        await using var rig = await EditionRig.CreateAsync(_worker);
        var echo = await rig.ArtistAsync("Echo and the Bunnymen", EditionGenerators.MixMinimum);
        await rig.ArtistAsync("Iron Mirrors", 1);
        rig.At(3, 2, 12);
        var day = new DateOnly(2026, 3, 2);
        var artistIds = await rig.Taste.Library.Database.ReadAsync(c =>
            c.Query("SELECT id FROM artist WHERE name IN ('Iron Mirrors', 'Echo and the Bunnymen') ORDER BY name DESC", r => r.GetInt64(0)));
        var rows = echo.Select(track => new DraftRow(new ExposureEntry("library", 1, null, null, track), track)).ToArray();
        Assert.That(await rig.Store.PublishAsync([
            new EditionDraft(EditionCatalog.Mix, 1, day, rows)
            {
                Subtitle = "Rock · Iron Mirrors and Echo and the Bunnymen",
                Artists = artistIds,
            },
            new EditionDraft(EditionCatalog.Mix, 2, day, rows)
            {
                Subtitle = "Echo and the Bunnymen",
                Artists = [artistIds[1]],
            },
        ]), Is.True);

        var states = (await rig.Store.StatesAsync()).Where(state => state.List == EditionCatalog.Mix).ToArray();
        var expected = new[] { "Rock · Iron Mirrors" + conjunction + "Echo and the Bunnymen", "Echo and the Bunnymen" };
        Assert.That(states.Select(state => state.Subtitle), Is.EqualTo(expected));
        var editions = await Task.WhenAll(states.Select(state => rig.Store.OpenAsync(state.IssueId!.Value)));
        Assert.That(editions.Select(edition => edition!.Subtitle), Is.EqualTo(expected));
    }

    [Test]
    public async Task TheNextNightBringsANewEditionAndThePreviousOneStaysWithinReach()
    {
        await using var rig = await EditionRig.CreateAsync(_worker);
        await ManyUnheardAsync(rig);
        var first = (await rig.MakeAsync(EditionCatalog.Discoveries))!;
        Assert.That(first.PreviousId, Is.Null);
        Assert.That(first.Day, Is.EqualTo(new DateOnly(2026, 2, 23)), "the Monday before");

        rig.At(3, 2, 3, 30);
        await rig.Service.RunDueAsync(ahead: true);
        Assert.That((await rig.ShownAsync(EditionCatalog.Discoveries))!.Id, Is.EqualTo(first.Id), "ready, but it is not four yet");

        rig.At(3, 2, 4);
        var second = (await rig.ShownAsync(EditionCatalog.Discoveries))!;
        Assert.That(second.Day, Is.EqualTo(new DateOnly(2026, 3, 2)));
        Assert.That(second.PreviousId, Is.EqualTo(first.Id));
        Assert.That(EditionRig.Tracks(await rig.Store.OpenAsync(first.Id)), Is.EqualTo(EditionRig.Tracks(first)), "as it was published");
    }

    [Test]
    public async Task ALateEditionShowsThePreviousOneWithAMarkUntilItIsMade()
    {
        await using var rig = await EditionRig.CreateAsync(_worker);
        await ManyUnheardAsync(rig);
        var first = (await rig.MakeAsync(EditionCatalog.Discoveries))!;

        rig.At(3, 2, 8, 10);
        var late = await rig.Store.StateAsync(EditionCatalog.Discoveries, 0);
        Assert.That((late.IssueId, late.Delayed), Is.EqualTo(((long?)first.Id, true)));

        rig.At(3, 2, 9, 30);
        await rig.Service.RunDueAsync(ahead: true);
        var made = await rig.Store.StateAsync(EditionCatalog.Discoveries, 0);
        Assert.That(made.IssueId, Is.Not.EqualTo(first.Id));
        Assert.That((made.Delayed, made.Next), Is.EqualTo((false, new DateOnly(2026, 3, 9))));
        Assert.That(await rig.Service.RunDueAsync(ahead: true), Is.Zero, "nothing is made twice");
    }

    [Test]
    public async Task AFlightChangesTheHourButNotTheNumberOfEditionsOfADay()
    {
        await using var rig = await EditionRig.CreateAsync(_worker);
        await rig.ArtistAsync("А", 3, listens: 2);
        rig.At(3, 10, 12);
        var here = (await rig.MakeAsync(EditionCatalog.OnRepeat))!;
        Assert.That(here.Day, Is.EqualTo(new DateOnly(2026, 3, 10)));

        // Ten hours to the west it is two in the morning of the same day: the edition of the day is out and stays.
        rig.Taste.Library.Time.SetLocalTimeZone(TimeZoneInfo.CreateCustomTimeZone("west", TimeSpan.FromHours(-10), "west", "west"));
        await rig.Service.RunDueAsync(ahead: true);
        Assert.That((await rig.ShownAsync(EditionCatalog.OnRepeat))!.Id, Is.EqualTo(here.Id));
        rig.At(3, 10, 5);
        await rig.Service.RunDueAsync(ahead: true);
        Assert.That(rig.Count("SELECT count(*) FROM generated_issue WHERE generator = 'on_repeat' AND issue_date = '2026-03-10'"), Is.EqualTo(1), "four o'clock came twice that day");

        rig.At(3, 11, 4);
        await rig.Service.RunDueAsync(ahead: true);
        Assert.That((await rig.ShownAsync(EditionCatalog.OnRepeat))!.Day, Is.EqualTo(new DateOnly(2026, 3, 11)), "by the clock of the new place");
    }

    [Test]
    public async Task AGenerationThatBreaksInTheMiddleLeavesThePreviousEditionWhole()
    {
        await using var rig = await EditionRig.CreateAsync(_worker);
        await ManyUnheardAsync(rig);
        var first = (await rig.MakeAsync(EditionCatalog.Discoveries))!;
        var issues = rig.Count("SELECT count(*) FROM generated_issue WHERE generator = 'discoveries'");
        var playlists = rig.Count("SELECT count(*) FROM playlist");

        // The tenth row of the new edition cannot be written.
        rig.MayFail = true;
        await rig.Writer.ExecuteAsync(c => c.Execute(
            "CREATE TRIGGER broken BEFORE INSERT ON generated_issue_item WHEN NEW.pos = 9 AND (SELECT generator FROM generated_issue WHERE id = NEW.issue_id) = 'discoveries' BEGIN SELECT raise(ABORT, 'killed'); END"));
        rig.At(3, 2, 4);
        await rig.Service.RunDueAsync(ahead: true);
        var shown = (await rig.ShownAsync(EditionCatalog.Discoveries))!;
        Assert.That(shown.Id, Is.EqualTo(first.Id));
        Assert.That(EditionRig.Tracks(shown), Is.EqualTo(EditionRig.Tracks(first)));
        Assert.That(rig.Count("SELECT count(*) FROM generated_issue WHERE generator = 'discoveries'"), Is.EqualTo(issues), "no part of it was left");
        Assert.That(rig.Count("SELECT count(*) FROM playlist WHERE source = 'discoveries'"), Is.EqualTo(1));
        Assert.That(playlists, Is.Positive);

        await rig.Writer.ExecuteAsync(c => c.Execute("DROP TRIGGER broken"));
        await rig.Service.RunDueAsync(ahead: true);
        Assert.That((await rig.ShownAsync(EditionCatalog.Discoveries))!.Id, Is.Not.EqualTo(first.Id), "made at the next occasion");
    }

    [Test]
    public async Task AnEditionKeepsATrackWhoseFileIsGone()
    {
        await using var rig = await EditionRig.CreateAsync(_worker);
        await ManyUnheardAsync(rig);
        var edition = (await rig.MakeAsync(EditionCatalog.Discoveries))!;
        var gone = EditionRig.Tracks(edition)[0];
        await rig.Writer.ExecuteAsync(c => c.Execute("UPDATE track SET state = 'trashed' WHERE id = @id", ("@id", gone)));

        var rows = (await rig.Store.OpenAsync(edition.Id))!.Rows;
        Assert.That(rows, Has.Count.EqualTo(edition.Rows.Count));
        Assert.That(rows.Where(r => !r.Playable).Select(r => r.TrackId), Is.EqualTo(new long?[] { gone }));
    }

    [Test]
    public async Task OnlyTheLastEditionsKeepTheirPlaylists()
    {
        await using var rig = await EditionRig.CreateAsync(_worker);
        await rig.ArtistAsync("А", 3, listens: 2);
        for (var day = 2; day <= 8; day++)
        {
            rig.At(3, day, 12);
            await rig.Service.RunDueAsync(ahead: true);
        }

        Assert.That(rig.Count("SELECT count(*) FROM generated_issue WHERE generator = 'on_repeat'"), Is.EqualTo(7), "the rows stay for the rule of four weeks");
        Assert.That(rig.Count("SELECT count(*) FROM playlist WHERE source = 'on_repeat'"), Is.EqualTo(3));
        var shown = (await rig.ShownAsync(EditionCatalog.OnRepeat))!;
        Assert.That(await rig.Store.IssueOfPlaylistAsync(shown.PlaylistId!.Value), Is.EqualTo(shown.Id));
    }

    [Test]
    public async Task AnEmptyLibraryWaitsForItsFirstTrack()
    {
        await using var rig = await EditionRig.CreateAsync(_worker);

        Assert.That(await rig.Service.RunDueAsync(ahead: true), Is.Zero);
        Assert.That((await rig.Store.StatesAsync()).Select(s => s.Hint), Is.All.EqualTo(EditionHint.NotReady));

        await rig.ArtistAsync("А", 1, listens: 1);
        Assert.That(await rig.Service.RunDueAsync(ahead: true), Is.Positive, "not a day later");
    }

    [Test]
    public async Task TheMigrationKeepsTheQueueOfTheLastReleaseAndAddsTheTables()
    {
        var path = Path.Combine(Path.GetTempPath(), "pocketmusic-editions-" + Guid.NewGuid().ToString("N") + ".db");
        try
        {
            using var connection = new SqliteConnection($"Data Source={path};Pooling=False");
            connection.Open();

            // 0.4.0, the release of M3.
            await new MigrationRunner(MigrationRunner.LoadEmbedded().Where(m => m.Version <= 36)).ApplyAsync(connection, CancellationToken.None);
            connection.Execute(
                """
                INSERT INTO recording (id, title, duration_ms) VALUES (1, 'Песня', 200000);
                INSERT INTO track (id, recording_id, title_norm, added_at) VALUES (1, 1, 'песня', 1);
                INSERT INTO queue_entry (entry_id, seq, track_id, part, source_index, origin_surface_type, origin_surface_id) VALUES (5, 1, 1, 'source', 0, 'album', '7'), (6, 2, 1, 'manual', -1, 'queue_manual', NULL);
                """);

            await new MigrationRunner().ApplyAsync(connection, CancellationToken.None);

            Assert.Multiple(() =>
            {
                Assert.That(MigrationRunner.GetVersion(connection), Is.EqualTo(new MigrationRunner().LatestVersion));
                Assert.That(connection.Query("SELECT entry_id, part, origin_surface_type FROM queue_entry ORDER BY seq", r => (r.GetInt64(0), r.GetString(1), r.GetString(2))),
                    Is.EqualTo(new[] { (5L, "source", "album"), (6L, "manual", "queue_manual") }));
                Assert.That(() => connection.Execute("INSERT INTO queue_entry (entry_id, seq, track_id, part, source_index) VALUES (7, 3, 1, 'autoplay', -1)"), Throws.Nothing);
                foreach (var table in new[] { "generated_issue", "generated_issue_item", "release_offer", "discovery_shelf", "discovery_search" })
                {
                    Assert.That(connection.Scalar<long>($"SELECT count(*) FROM {table}"), Is.Zero, table);
                    Assert.That(TableClasses.Classify(table), Is.EqualTo(TableClass.Private), table + " follows from the taste");
                }

                Assert.That(TableClasses.Classify("fresh_release"), Is.EqualTo(TableClass.Excluded));
            });
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Test]
    public async Task AFlightToTheWestBeforeTheHourMovesTheHourAndOneAfterItHidesNothing()
    {
        await using var rig = await EditionRig.CreateAsync(_worker);
        await ManyUnheardAsync(rig);
        var first = (await rig.MakeAsync(EditionCatalog.Discoveries))!;

        // Made at half past three for four o'clock; then the phone lands where it is half past midnight.
        rig.At(3, 2, 3, 30);
        await rig.Service.RunDueAsync(ahead: true);
        rig.Taste.Library.Time.SetLocalTimeZone(Zone(-3));
        Assert.That((await rig.ShownAsync(EditionCatalog.Discoveries))!.Id, Is.EqualTo(first.Id));
        rig.At(3, 2, 2);
        Assert.That((await rig.ShownAsync(EditionCatalog.Discoveries))!.Id, Is.EqualTo(first.Id), "four o'clock of the place it was made in is not four o'clock here");
        rig.At(3, 2, 4);
        var second = (await rig.ShownAsync(EditionCatalog.Discoveries))!;
        Assert.That(second.Id, Is.Not.EqualTo(first.Id));

        // It is out: where it is one in the morning again it stays out.
        rig.Taste.Library.Time.SetLocalTimeZone(Zone(-6));
        Assert.That((await rig.ShownAsync(EditionCatalog.Discoveries))!.Id, Is.EqualTo(second.Id));
        Assert.That(rig.Count("SELECT count(*) FROM generated_issue WHERE generator = 'discoveries' AND issue_date = '2026-03-02'"), Is.EqualTo(1));
    }

    [Test]
    public async Task TheAppThatComesToTheFrontMakesOnlyWhatShouldBeOut()
    {
        await using var rig = await EditionRig.CreateAsync(_worker);
        await ManyUnheardAsync(rig);
        var first = (await rig.MakeAsync(EditionCatalog.Discoveries))!;

        // Half past three, on the battery and in the hand: the editions of four o'clock belong to the night jobs.
        rig.At(3, 2, 3, 30);
        Assert.That(await rig.Service.RunDueAsync(ahead: false), Is.EqualTo(1), "only «Сейчас подходит» of midnight");
        Assert.That(rig.Count("SELECT count(*) FROM generated_issue WHERE issue_date = '2026-03-02'"), Is.Zero);

        rig.At(3, 2, 8, 10);
        Assert.That(await rig.Service.RunDueAsync(ahead: false), Is.Positive, "the night had no charger and no rest");
        Assert.That((await rig.ShownAsync(EditionCatalog.Discoveries))!.Id, Is.Not.EqualTo(first.Id));
    }

    [Test]
    public async Task AnOldEditionShowsAReleaseAsItWasAndWhatHappenedToItSince()
    {
        await using var rig = await EditionRig.CreateAsync(_worker);
        ReleaseOffer Offer(string title) => new(0, "mbrg:g1", "Чужой", title) { Date = "2026-02-20", Reason = new(ExplanationKind.NewRelease, "Чужой", "Чужой") };
        Task PublishAsync(int day, int month, string title) => rig.Store.PublishAsync([new EditionDraft(EditionCatalog.ReleaseRadar, 0, new DateOnly(2026, month, day),
            [new DraftRow(new ExposureEntry("follow", 1, null, Offer(title).Reason), 0, Offer(title))])]);
        await PublishAsync(27, 2, "Рабочее название");
        var old = (await rig.ShownAsync(EditionCatalog.ReleaseRadar))!;

        rig.At(3, 6, 12);
        await PublishAsync(6, 3, "Альбом");
        var current = (await rig.ShownAsync(EditionCatalog.ReleaseRadar))!;
        Assert.That(current.Rows.Single().Title, Is.EqualTo("Альбом"));
        Assert.That((await rig.Store.OpenAsync(old.Id))!.Rows.Single().Title, Is.EqualTo("Рабочее название"), "as it came out");

        await rig.Store.MarkOfferAsync(current.Rows.Single().Offer!.Id, OfferStatus.Dismissed);
        foreach (var issue in new[] { old.Id, current.Id })
        {
            Assert.That((await rig.Store.OpenAsync(issue))!.Rows.Single().Offer!.Status, Is.EqualTo(OfferStatus.Dismissed), "the row stays, its state is of now");
        }
    }

    // The mixes of a day as they come from the generator: a number and so many rows each; none makes the empty edition of a run without mixes.
    private static async Task<Func<int, (int Slot, int Rows)[], Task<Dictionary<int, long>>>> MixesAsync(EditionRig rig)
    {
        var tracks = new List<(long Track, long Recording)>();
        for (var i = 0; i < 40; i++)
        {
            var track = await rig.Taste.TrackAsync("Трек " + i, "Исполнитель " + i % 8);
            tracks.Add((track, rig.Count("SELECT recording_id FROM track WHERE id = @id", ("@id", track))));
        }

        return async (day, mixes) =>
        {
            var date = new DateOnly(2026, 3, day);
            EditionDraft[] drafts = mixes.Length == 0 ? [new EditionDraft(EditionCatalog.Mix, 0, date, []) { Hint = EditionHint.SmallCollection }]
                : [.. mixes.Select(m => new EditionDraft(EditionCatalog.Mix, m.Slot, date,
                    tracks.Take(m.Rows).Select(t => new DraftRow(new ExposureEntry("library", 1, null, null, t.Track), t.Recording)).ToArray()) { Subtitle = "Рэп · " + m.Slot })];
            Assert.That(await rig.Store.PublishAsync(drafts), Is.True);
            return mixes.ToDictionary(m => m.Slot, m => rig.Count("SELECT max(id) FROM generated_issue WHERE generator = 'mix' AND slot = @slot", ("@slot", m.Slot)));
        };
    }

    private static async Task<Dictionary<int, long?>> ShownMixesAsync(EditionRig rig, bool home) =>
        (home ? await rig.Store.HomeAsync(EditionCatalog.Mix) : (await rig.Store.StatesAsync()).Where(s => s.List == EditionCatalog.Mix).ToArray())
            .Where(s => !home || s.IssueId is not null).ToDictionary(s => s.Slot, s => s.IssueId);

    [Test]
    public async Task OnceTheMixesHaveFamiliesTheOnesMadeBeforeNoLongerStandInAndAShortMixShowsTheLastOfItsFamily()
    {
        await using var rig = await EditionRig.CreateAsync(_worker);
        var tracks = new List<(long Track, long Recording)>();
        for (var i = 0; i < 30; i++)
        {
            var track = await rig.Taste.TrackAsync("Трек " + i, "Исполнитель " + i % 8);
            tracks.Add((track, rig.Count("SELECT recording_id FROM track WHERE id = @id", ("@id", track))));
        }

        async Task<Dictionary<int, long>> PublishAsync(int day, params (int Slot, GenreFamily? Family)[] mixes)
        {
            Assert.That(await rig.Store.PublishAsync([.. mixes.Select(m => new EditionDraft(EditionCatalog.Mix, m.Slot, new DateOnly(2026, 3, day),
                tracks.Select(t => new DraftRow(new ExposureEntry("library", 1, null, null, t.Track), t.Recording)).ToArray()) { Family = m.Family })]), Is.True);
            return mixes.ToDictionary(m => m.Slot, m => rig.Count("SELECT max(id) FROM generated_issue WHERE generator = 'mix' AND slot = @slot", ("@slot", m.Slot)));
        }

        await PublishAsync(1, (1, null), (2, null), (3, null));
        Assert.That((await ShownMixesAsync(rig, home: true)).Keys, Is.EqualTo(new[] { 1, 2, 3 }), "the mixes made before the families stand while they are all there is");

        // The first night with families made two mixes; the third number of yesterday may belong to another kind of music now.
        rig.At(3, 2, 12);
        var first = await PublishAsync(2, (1, GenreFamily.HipHop), (2, GenreFamily.Rock));
        foreach (var home in new[] { true, false })
        {
            Assert.That(await ShownMixesAsync(rig, home), Is.EqualTo(new Dictionary<int, long?> { [1] = first[1], [2] = first[2] }), home ? "home" : "the list");
        }

        Assert.That((await rig.Store.StateAsync(EditionCatalog.Mix, 3)).IssueId, Is.Null);
        Assert.That((await rig.Store.OpenAsync(first[1]))!.PreviousId, Is.Null, "yesterday's first mix was of no family");

        // The next night the rap was too short: its number shows its last edition, of its own family.
        rig.At(3, 3, 12);
        var next = await PublishAsync(3, (2, GenreFamily.Rock));
        Assert.That(await ShownMixesAsync(rig, home: true), Is.EqualTo(new Dictionary<int, long?> { [1] = first[1], [2] = next[2] }));
        Assert.That((await rig.Store.OpenAsync(next[2]))!.PreviousId, Is.EqualTo(first[2]));
    }

    [Test]
    public async Task TheMixesMadeBeforeTheFamiliesStayOnHomeUntilTheFirstOnesWithAFamilyAreOut()
    {
        await using var rig = await EditionRig.CreateAsync(_worker);
        var tracks = new List<(long Track, long Recording)>();
        for (var i = 0; i < 30; i++)
        {
            var track = await rig.Taste.TrackAsync("Трек " + i, "Исполнитель " + i % 8);
            tracks.Add((track, rig.Count("SELECT recording_id FROM track WHERE id = @id", ("@id", track))));
        }

        Task PublishAsync(int day, params (int Slot, GenreFamily? Family)[] mixes) => rig.Store.PublishAsync([.. mixes.Select(m => new EditionDraft(EditionCatalog.Mix, m.Slot,
            new DateOnly(2026, 3, day), tracks.Select(t => new DraftRow(new ExposureEntry("library", 1, null, null, t.Track), t.Recording)).ToArray()) { Family = m.Family })]);

        await PublishAsync(1, (1, null), (2, null), (3, null));
        var before = await ShownMixesAsync(rig, home: true);

        // The night run at three saved the first mixes with families; they are out at four.
        rig.At(3, 2, 3);
        await PublishAsync(2, (1, GenreFamily.HipHop), (4, GenreFamily.Rock));
        Assert.That(await ShownMixesAsync(rig, home: true), Is.EqualTo(before), "Home is not left without mixes for an hour");

        rig.At(3, 2, 4);
        Assert.That((await ShownMixesAsync(rig, home: true)).Keys, Is.EqualTo(new[] { 1, 4 }));
    }

    [Test]
    public async Task ATrackThatLeftTheStoreOfTheNetworkSinceItWasChosenStaysOutOfTheEdition()
    {
        await using var rig = await EditionRig.CreateAsync(_worker);
        var kept = await rig.Taste.NetworkTrackAsync("Осталась", "Чужой");
        var gone = await rig.Taste.NetworkTrackAsync("Ушла", "Чужой");
        var own = await rig.Taste.TrackAsync("Своя", "Свой");
        DraftRow Row(long track, long recording) => new(new ExposureEntry("library", 1, null, null, track), recording);
        var draft = new EditionDraft(EditionCatalog.OnRepeat, 0, new DateOnly(2026, 3, 1), [Row(kept, kept), Row(gone, gone), Row(own, own)]);
        await rig.Writer.ExecuteAsync(c => c.Execute("DELETE FROM network_track WHERE num = -@gone", ("@gone", gone)));

        Assert.That(await rig.Store.PublishAsync([draft]), Is.True);

        Assert.That((await rig.ShownAsync(EditionCatalog.OnRepeat))!.Rows.Select(r => (r.Position, r.Title)), Is.EqualTo(new[] { (0, "Осталась"), (1, "Своя") }));
    }

    [Test]
    public async Task AMixThatFellBelowItsMinimumSinceItWasChosenLeavesTheOneBeforeIt()
    {
        await using var rig = await EditionRig.CreateAsync(_worker);
        var gone = await rig.Taste.NetworkTrackAsync("Ушла", "Чужой");
        var rows = new List<DraftRow> { new(new ExposureEntry("network", 1, null, null, gone), gone) };
        for (var i = 0; i < 20; i++)
        {
            var track = await rig.Taste.TrackAsync("Трек " + i, "Исполнитель " + i % 8);
            rows.Add(new(new ExposureEntry("library", 1, null, null, track), rig.Count("SELECT recording_id FROM track WHERE id = @id", ("@id", track))));
        }

        await rig.Writer.ExecuteAsync(c => c.Execute("DELETE FROM network_track WHERE num = -@gone", ("@gone", gone)));
        EditionDraft Mix(int slot, IEnumerable<DraftRow> tracks) =>
            new(EditionCatalog.Mix, slot, new DateOnly(2026, 3, 1), [.. tracks]) { Subtitle = "Рэп · " + slot, Facet = ("model", [1, 0]) };

        Assert.That(await rig.Store.PublishAsync([Mix(1, rows.Take(EditionGenerators.MixMinimum))]), Is.False);
        Assert.That(rig.Count("SELECT (SELECT count(*) FROM generated_issue) + (SELECT count(*) FROM playlist WHERE kind = 'generated')"), Is.Zero);
        Assert.That(rig.Taste.Library.Read(EditionStore.HadFacetMixes), Is.False, "nobody has seen a mix by the sound yet");

        Assert.That(await rig.Store.PublishAsync([Mix(1, rows.Skip(1)), Mix(2, rows.Skip(1))]), Is.True);
        var before = await ShownMixesAsync(rig, home: false);
        var playlist = rig.Count("SELECT playlist_id FROM generated_issue WHERE id = @id", ("@id", before[1]));

        await rig.Writer.ExecuteAsync(c => c.Execute("UPDATE generated_issue SET made = 'phone:1'"));

        // «Собрать миксы»: the first one has fourteen tracks left, the second one fifteen.
        Assert.That(await rig.Store.PublishAsync([Mix(1, rows.Take(EditionGenerators.MixMinimum)), Mix(2, rows.Take(EditionGenerators.MixMinimum + 1))], replace: true), Is.True);
        var after = await ShownMixesAsync(rig, home: false);
        Assert.That(after[1], Is.EqualTo(before[1]).And.Not.Null);
        Assert.That(EditionRig.Tracks(await rig.Store.OpenAsync(after[1]!.Value)), Has.Length.EqualTo(20));
        Assert.That(rig.Count("SELECT count(*) FROM playlist WHERE id = @id", ("@id", playlist)), Is.EqualTo(1));
        Assert.That(after[2], Is.Not.EqualTo(before[2]).And.Not.Null);
        Assert.That(rig.Count("SELECT count(*) FROM generated_issue WHERE made IS NOT NULL OR remade = 0"), Is.Zero, "the day is not the run of the other device any more");
        Assert.That(EditionRig.Tracks(await rig.Store.OpenAsync(after[2]!.Value)), Has.Length.EqualTo(EditionGenerators.MixMinimum).And.None.EqualTo(gone));
    }

    [Test]
    public async Task AMixCountsOnlyTheTracksItWillShow([Values("refused", "hidden", "disliked", "hidden after its download")] string change)
    {
        await using var rig = await EditionRig.CreateAsync(_worker);
        var rows = new List<DraftRow>();
        for (var i = 0; i < 20; i++)
        {
            var track = await rig.Taste.TrackAsync("Трек " + i, "Исполнитель " + i % 8);
            rows.Add(new(new ExposureEntry("library", 1, null, null, track), rig.Count("SELECT recording_id FROM track WHERE id = @id", ("@id", track))));
        }

        var network = await rig.Taste.NetworkTrackAsync("Поток", "Чужой");
        var stream = new DraftRow(new ExposureEntry("network", 1, null, null, network), network);
        var (own, owned) = (rows[0].Entry.TrackId!.Value, rows[19].Entry.TrackId!.Value);

        // Made in the evening for the morning.
        EditionDraft Mix(IEnumerable<DraftRow> tracks) => new(EditionCatalog.Mix, 1, new DateOnly(2026, 3, 2), [.. tracks]) { Subtitle = "Рэп · 1" };
        Assert.That(await rig.Store.PublishAsync([Mix(rows)]), Is.True);
        var before = rig.Count("SELECT id FROM generated_issue WHERE generator = 'mix'");
        if (change == "disliked")
        {
            await rig.Taste.Reactions.ReactAsync(own, TasteReaction.LessLike, "menu");
        }
        else
        {
            await rig.Writer.ExecuteAsync(c => c.Execute(change switch
            {
                "refused" => "UPDATE network_track SET refused = 1 WHERE num = @network",
                "hidden" => "UPDATE track SET hidden_at = 1 WHERE id = @own",
                _ => "UPDATE network_track SET owned_track_id = @owned WHERE num = @network; UPDATE track SET hidden_at = 1 WHERE id = @owned",
            }, ("@network", -network), ("@own", own), ("@owned", owned)));
        }

        // Fifteen with the one that is gone, then sixteen.
        Assert.That(await rig.Store.PublishAsync([Mix([stream, .. rows.Take(14)])], replace: true), Is.False);
        Assert.That(rig.Count("SELECT id FROM generated_issue WHERE generator = 'mix'"), Is.EqualTo(before));
        Assert.That(await rig.Store.PublishAsync([Mix([stream, .. rows.Take(15)])], replace: true), Is.True);
        rig.At(3, 2, 12);
        Assert.That(EditionRig.Tracks(await rig.ShownAsync(EditionCatalog.Mix, 1)), Has.Length.EqualTo(EditionGenerators.MixMinimum));
        Assert.That(rig.Count("SELECT count(*) FROM generated_issue_item"), Is.EqualTo(EditionGenerators.MixMinimum));
    }

    [Test]
    public void TheRowsOfTheLastMixOfANumberAreRepeatsOnlyForAMixOfItsFamily()
    {
        using var connection = new SqliteConnection("Data Source=:memory:");
        connection.Open();
        connection.Execute(
            """
            CREATE TABLE generated_issue (id INTEGER PRIMARY KEY, generator TEXT, slot INTEGER, issue_date TEXT, facet_model TEXT, family TEXT);
            CREATE TABLE generated_issue_item (issue_id INTEGER, track_id INTEGER, recording_id INTEGER, offer_id INTEGER);
            CREATE TABLE track (id INTEGER PRIMARY KEY, recording_id INTEGER);
            CREATE TABLE release_offer (id INTEGER PRIMARY KEY, key TEXT);
            INSERT INTO generated_issue VALUES (1, 'mix', 1, '2026-03-01', 'test', NULL);
            INSERT INTO generated_issue_item VALUES (1, NULL, 7, NULL), (1, NULL, 8, NULL);
            """);
        var at = new DateTime(2026, 3, 2, 4, 0, 0);

        Assert.That(EditionData.PreviousRows(connection, EditionCatalog.Mix, 1, at, bySound: true), Is.EquivalentTo(new[] { "track:7", "track:8" }));
        Assert.That(EditionData.PreviousRows(connection, EditionCatalog.Mix, 1, at, bySound: true, GenreFamily.Rock), Is.Empty,
            "the mix made before the families was another one, whatever tracks it shares with the first mix of rock");
        connection.Execute("UPDATE generated_issue SET family = 'Rock'");
        Assert.That(EditionData.PreviousRows(connection, EditionCatalog.Mix, 1, at, bySound: true, GenreFamily.Rock), Has.Count.EqualTo(2));
        Assert.That(EditionData.PreviousRows(connection, EditionCatalog.Mix, 1, at, bySound: true, GenreFamily.Jazz), Is.Empty);
    }

    [Test]
    public async Task AMixWithoutAnEditionTodayShowsTheOneOfYesterdayAndAShortOneIsNoEdition()
    {
        await using var rig = await EditionRig.CreateAsync(_worker);
        var publish = await MixesAsync(rig);
        var yesterday = await publish(1, [(1, 30), (2, 30), (3, 1)]);

        // Today the second mix gathered too few tracks and has no edition; the third one was written before the rule, with one row.
        rig.At(3, 2, 12);
        var today = (await publish(2, [(1, 30)]))[1];
        var shown = new Dictionary<int, long?> { [1] = today, [2] = yesterday[2] };
        foreach (var home in new[] { true, false })
        {
            Assert.That(await ShownMixesAsync(rig, home), Is.EqualTo(shown), home ? "home" : "the list");
        }

        Assert.That((await rig.Store.StateAsync(EditionCatalog.Mix, 2)).IssueId, Is.EqualTo(yesterday[2]));
        var third = await rig.Store.StateAsync(EditionCatalog.Mix, 3);
        Assert.That((third.IssueId, third.LastIssueId), Is.EqualTo(((long?)null, (long?)null)), "a mix of one row is no past edition either");
        Assert.That((await rig.Store.OpenAsync(today))!.PreviousId, Is.EqualTo(yesterday[1]));

        // A night that made no mix at all: the mixes of the days before stay, without the line of the empty run.
        rig.At(3, 3, 12);
        await publish(3, []);
        Assert.That(await ShownMixesAsync(rig, home: false), Is.EqualTo(shown));

        // Two weeks later the last edition of a number is no longer shown.
        rig.At(3, 16, 12);
        await publish(16, [(1, 30)]);
        foreach (var home in new[] { true, false })
        {
            Assert.That((await ShownMixesAsync(rig, home)).Keys, Is.EqualTo(new[] { 1 }), home ? "home" : "the list");
        }
    }

    [Test]
    public async Task TheMixesShownAreCalledOneTwoThreeWhateverTheirSlotsAndASlotThatIsNotShownKeepsItsNumber()
    {
        await using var rig = await EditionRig.CreateAsync(_worker);
        var publish = await MixesAsync(rig);
        var changes = 0;
        rig.Store.NumbersChanged += () => changes++;

        // The second mix gathered too few tracks: its slot stays free, and the ones after it close the gap.
        var first = await publish(1, [(1, 30), (3, 30), (4, 30)]);
        foreach (var home in new[] { true, false })
        {
            var states = home ? await rig.Store.HomeAsync(EditionCatalog.Mix) : (await rig.Store.StatesAsync()).Where(s => s.List == EditionCatalog.Mix).ToArray();
            Assert.That(states.Select(s => (s.Slot, s.Title)), Is.EqualTo(new[] { (1, "Микс 1"), (3, "Микс 2"), (4, "Микс 3") }), home ? "home" : "the list");
        }

        Assert.That((changes, rig.Store.Numbers.Shown), Is.EqualTo((1, new[] { 1, 3, 4 })), "the same numbers read again change nothing");
        var third = (await rig.Store.OpenAsync(first[3]))!;
        Assert.That((third.Slot, third.Title, (await rig.Store.StateAsync(EditionCatalog.Mix, 3)).Title), Is.EqualTo((3, "Микс 2", "Микс 2")));
        Assert.That(EditionCatalog.Source(third).Title, Is.EqualTo("slot:3"), "the queue keeps the slot");
        Assert.That(EditionCatalog.QueueTitle(EditionCatalog.Source(third), rig.Store.Numbers), Is.EqualTo("Микс 2"));
        Assert.That((await rig.Store.StateAsync(EditionCatalog.Mix, 2)).Title, Is.EqualTo("Микс 2"), "a slot that is not shown keeps its number");
        Assert.That(await PlaylistNameAsync(third.PlaylistId!.Value), Is.EqualTo("Микс 2"));
        Assert.That(rig.Taste.Library.Read(c => c.Scalar<string>("SELECT name FROM playlist WHERE id = @id", ("@id", third.PlaylistId))), Is.EqualTo("Микс 3"),
            "the playlist is stored by its slot");

        // Two weeks later the first mix is gone: the third one is the first now, also its edition behind «Прошлый выпуск».
        rig.At(3, 16, 12);
        var later = await publish(16, [(3, 30), (4, 30)]);
        Assert.That((await rig.Store.HomeAsync(EditionCatalog.Mix)).Select(s => (s.Slot, s.Title)), Is.EqualTo(new[] { (3, "Микс 1"), (4, "Микс 2") }));
        Assert.That(changes, Is.EqualTo(2));
        var current = (await rig.Store.OpenAsync(later[3]))!;
        Assert.That(current.PreviousId, Is.EqualTo(first[3]));
        Assert.That((await rig.Store.OpenAsync(current.PreviousId!.Value))!.Title, Is.EqualTo("Микс 1"));
        Assert.That(await PlaylistNameAsync(third.PlaylistId.Value), Is.EqualTo("Микс 1"));

        async Task<string> PlaylistNameAsync(long playlist) => (await new LibraryListSource(rig.Taste.Library.Database,
            new ListSpec(Section.Playlists, new(ListSort.Name), Playlist: playlist), rig.Taste.Library.Time).GetPageAsync(0)).Single().Title;
    }

    [Test]
    public async Task AfterTheUpdateAShortOrAnEmptyMixOfTheLatestRunGivesWayToItsLastFullEdition()
    {
        await using var rig = await EditionRig.CreateAsync(_worker);
        var publish = await MixesAsync(rig);
        var full = await publish(1, [(1, 30), (2, 30)]);

        // Made before the update: one row in the first mix, nothing new in the second, one row in a third that never had more.
        rig.At(3, 2, 12);
        var track = rig.Count("SELECT min(id) FROM track");
        var row = new DraftRow(new ExposureEntry("library", 1, null, null, track), rig.Count("SELECT recording_id FROM track WHERE id = @id", ("@id", track)));
        var drafts = new EditionDraft[]
        {
            new(EditionCatalog.Mix, 1, new DateOnly(2026, 3, 2), [row]),
            new(EditionCatalog.Mix, 2, new DateOnly(2026, 3, 2), []) { Hint = EditionHint.NothingNew },
            new(EditionCatalog.Mix, 3, new DateOnly(2026, 3, 2), [row]),
        };
        Assert.That(await rig.Store.PublishAsync(drafts), Is.True);

        foreach (var home in new[] { true, false })
        {
            Assert.That(await ShownMixesAsync(rig, home), Is.EqualTo(new Dictionary<int, long?> { [1] = full[1], [2] = full[2] }), home ? "home" : "the list");
        }

        Assert.That((await rig.Store.StateAsync(EditionCatalog.Mix, 1)).IssueId, Is.EqualTo(full[1]));
        Assert.That((await rig.Store.StateAsync(EditionCatalog.Mix, 3)).IssueId, Is.Null);
    }

    private static TimeZoneInfo Zone(int hours) => TimeZoneInfo.CreateCustomTimeZone("zone" + hours, TimeSpan.FromHours(hours), "zone", "zone");

    private static async Task ManyUnheardAsync(EditionRig rig)
    {
        for (var i = 0; i < 70; i++)
        {
            await rig.Taste.TrackAsync("Новая " + i, "Исполнитель " + i);
        }
    }
}
