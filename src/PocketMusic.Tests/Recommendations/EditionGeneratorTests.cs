using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Recommendations;
using PocketMusic.Core.Recommendations.Control;
using PocketMusic.Core.Recommendations.Editions;
using PocketMusic.Core.Recommendations.Explanations;
using PocketMusic.Core.Recommendations.Graph;
using PocketMusic.Core.Recommendations.Ranking;
using PocketMusic.Core.Recommendations.Signals;
using PocketMusic.Core.Sources.Imports;
using PocketMusic.Tests.Worker;

namespace PocketMusic.Tests.Recommendations;

/// <summary>
/// What stands in each generated list made of the collection, and what it says when there is nothing.
/// </summary>
[TestFixture(false)]
[TestFixture(true)]
public sealed class EditionGeneratorTests(bool worker)
{
    private readonly ComparedWorker? _worker = worker ? new ComparedWorker() : null;

    [OneTimeTearDown]
    public void EndTheWorker() => _worker?.Dispose();

    [TestCase("skip_next", 0.01, 200, true)]
    [TestCase("completed", 0.5, 200, true)]
    [TestCase("completed", 0.5, 400, false)]
    [TestCase("completed", 1.0, 200, false)]
    public async Task OnlyTheFinishedShareOfImportsWarmsDiscoveries(string reason, double weight, int count, bool cold)
    {
        await using var rig = await EditionRig.CreateAsync(_worker);
        await rig.ArtistAsync("Unheard", 12);
        await rig.WarmUpAsync(count);
        await rig.Writer.ExecuteAsync(c => c.Execute(
            """
            UPDATE play_event SET counted = 0, surface_type = 'import', end_reason = @reason, import_weight = @weight,
                played_ms = CASE WHEN @weight = 0.5 THEN 0 ELSE duration_ms * @weight END
            WHERE session_id = 'warm'
            """, ("@reason", reason), ("@weight", weight)));

        var edition = await rig.MakeAsync(EditionCatalog.Discoveries);

        Assert.That(edition!.ColdStart, Is.EqualTo(cold));
    }

    [Test]
    public async Task HeardIsHalfATrackOrFourMinutesOfALongOne()
    {
        await using var rig = await EditionRig.CreateAsync(_worker);
        var longOne = await rig.Taste.TrackAsync("Длинный", "А", durationMs: 12 * 60_000);
        var skipped = await rig.Taste.TrackAsync("Скип", "Б", durationMs: 3 * 60_000);
        var untouched = await rig.Taste.TrackAsync("Новый", "В");
        await rig.Taste.ListenAsync(longOne, 5.0 / 12);
        await rig.Taste.ListenAsync(skipped, 20.0 / 180);

        Assert.That(EditionRig.Tracks(await rig.MakeAsync(EditionCatalog.Discoveries)), Is.EquivalentTo(new[] { skipped, untouched }));
    }

    [Test]
    public async Task DiscoveriesTakeTwoTracksOfAnArtistFromDifferentAlbumsNearestToTheTasteOfTheMonth()
    {
        await using var rig = await EditionRig.CreateAsync(_worker);
        await rig.WarmUpAsync();
        await rig.ArtistAsync("Любимый", 4, listens: 5, style: "рок");
        var one = await rig.Taste.ReleaseAsync("Первый", "Плодовитый");
        var two = await rig.Taste.ReleaseAsync("Второй", "Плодовитый");
        for (var i = 0; i < 10; i++)
        {
            await rig.Taste.TrackAsync("Плодовитая " + i, "Плодовитый", ["рок"], release: i % 2 == 0 ? one : two);
        }

        var other = new List<long>();
        for (var i = 0; i < 60; i++)
        {
            other.Add(await rig.Taste.TrackAsync("Прочая " + i, "Прочий " + i, [i < 20 ? "рок" : "опера"]));
        }

        var edition = (await rig.MakeAsync(EditionCatalog.Discoveries))!;
        Assert.That(edition.Rows, Has.Count.EqualTo(30));
        Assert.That(edition.ColdStart, Is.False);
        Assert.That(edition.Rows.Select(r => r.Reason), Has.None.Null);
        var prolific = edition.Rows.Where(r => r.Artist == "Плодовитый").ToArray();
        Assert.That(prolific.Select(r => r.Album), Is.EquivalentTo(new[] { "Первый", "Второй" }));
        Assert.That(edition.Rows.Count(r => other.IndexOf(r.TrackId!.Value) is >= 0 and < 20), Is.GreaterThan(10), "the style of the last weeks comes first");
        Assert.That(edition.Rows.Zip(edition.Rows.Skip(1)), Has.None.Matches<(EditionRow A, EditionRow B)>(p => p.A.Artist == p.B.Artist));
    }

    [Test]
    public async Task ADiscoveryNobodyTouchedRestsForFourWeeks()
    {
        await using var rig = await EditionRig.CreateAsync(_worker);
        for (var i = 0; i < 40; i++)
        {
            await rig.Taste.TrackAsync("Новая " + i, "Исполнитель " + i);
        }

        var first = EditionRig.Tracks(await rig.MakeAsync(EditionCatalog.Discoveries));
        rig.At(3, 2, 12);
        var second = EditionRig.Tracks(await rig.MakeAsync(EditionCatalog.Discoveries));
        Assert.That(second, Has.Length.EqualTo(10).And.None.Matches<long>(first.Contains));

        rig.At(3, 9, 12);
        await rig.Service.RunDueAsync(ahead: true);
        var third = await rig.Store.StateAsync(EditionCatalog.Discoveries, 0);
        Assert.That((third.IssueId, third.Hint), Is.EqualTo(((long?)null, (EditionHint?)EditionHint.OfferedRecently)));
        Assert.That(third.LastIssueId, Is.Not.Null, "the last one with tracks can be opened");

        rig.At(3, 23, 12);
        Assert.That(EditionRig.Tracks(await rig.MakeAsync(EditionCatalog.Discoveries)), Is.EquivalentTo(first), "28 days after 23 February");
    }

    [Test]
    public async Task WhenEverythingWasHeardDiscoveriesSaySo()
    {
        await using var rig = await EditionRig.CreateAsync(_worker);
        await rig.ArtistAsync("А", 3, listens: 1);
        await rig.Service.RunDueAsync(ahead: true);

        Assert.That((await rig.Store.StateAsync(EditionCatalog.Discoveries, 0)).Hint, Is.EqualTo(EditionHint.EverythingHeard));
    }

    [Test]
    public async Task OnRepeatPutsTheMostPlayedOfTheMonthFirstAndTheFreshOneAtATie()
    {
        await using var rig = await EditionRig.CreateAsync(_worker);
        var old = await rig.Taste.TrackAsync("Месяц назад", "А");
        var fresh = await rig.Taste.TrackAsync("На неделе", "Б");
        var rare = await rig.Taste.TrackAsync("Редкий", "В");
        var forgotten = await rig.Taste.TrackAsync("Давно", "Г");
        for (var i = 0; i < 12; i++)
        {
            await rig.Taste.ListenAsync(old, ago: TimeSpan.FromDays(27) + TimeSpan.FromMinutes(10 * i));
            await rig.Taste.ListenAsync(fresh, ago: TimeSpan.FromDays(2) + TimeSpan.FromMinutes(10 * i));
            await rig.Taste.ListenAsync(forgotten, ago: TimeSpan.FromDays(40) + TimeSpan.FromMinutes(10 * i));
        }

        await rig.Taste.ListenAsync(rare, ago: TimeSpan.FromDays(1));

        var edition = (await rig.MakeAsync(EditionCatalog.OnRepeat))!;
        Assert.That(EditionRig.Tracks(edition), Is.EqualTo(new[] { fresh, old, rare }));
        Assert.That(edition.Rows[0].Reason, Is.EqualTo(new Explanation(ExplanationKind.OnRepeat, Detail: "12")));
    }

    [Test]
    public async Task FavoritesPutWhatHasRestedForAWeekFirstAndAreShortWhenThereAreFew()
    {
        await using var rig = await EditionRig.CreateAsync(_worker);
        var yesterday = await rig.Taste.TrackAsync("Вчера", "А");
        var rested = await rig.Taste.TrackAsync("Отдохнул", "Б");
        var unloved = await rig.Taste.TrackAsync("Ровно", "В");
        foreach (var track in new[] { yesterday, rested })
        {
            await rig.Taste.LikeAsync(track, TimeSpan.FromDays(60));
        }

        await rig.Taste.ListenAsync(yesterday, ago: TimeSpan.FromDays(1));
        await rig.Taste.ListenAsync(rested, ago: TimeSpan.FromDays(10));
        await rig.Taste.ListenAsync(unloved, 0.55, PlayEndReasonOf.Skip, TimeSpan.FromDays(10));

        var tracks = EditionRig.Tracks(await rig.MakeAsync(EditionCatalog.FavoritesMix));
        Assert.That(tracks.Take(1), Is.EqualTo(new[] { rested }));
        Assert.That(tracks, Has.None.EqualTo(unloved));
    }

    [Test]
    public async Task ForgottenFavoritesReturnAfterSixtySilentDays()
    {
        await using var rig = await EditionRig.CreateAsync(_worker);
        var back = await rig.Taste.TrackAsync("Вернулся", "А");
        var sounding = await rig.Taste.TrackAsync("Звучит", "Б");
        for (var i = 0; i < 15; i++)
        {
            await rig.Taste.ListenAsync(back, ago: TimeSpan.FromDays(180 + i));
            await rig.Taste.ListenAsync(sounding, ago: TimeSpan.FromDays(180 + i));
        }

        await rig.Taste.ListenAsync(sounding, ago: TimeSpan.FromDays(30));

        var edition = (await rig.MakeAsync(EditionCatalog.ForgottenFavorites))!;
        Assert.That(EditionRig.Tracks(edition), Is.EqualTo(new[] { back }));
        Assert.That(edition.Rows[0].Reason!.Kind, Is.EqualTo(ExplanationKind.LongSilent));
    }

    [Test]
    public async Task WithAShortHistoryThereIsNothingToForget()
    {
        await using var rig = await EditionRig.CreateAsync(_worker);
        await rig.ArtistAsync("А", 3, listens: 3);
        await rig.Service.RunDueAsync(ahead: true);

        Assert.That((await rig.Store.StateAsync(EditionCatalog.ForgottenFavorites, 0)).Hint, Is.EqualTo(EditionHint.ShortHistory));
    }

    [Test]
    public async Task TwoTastesMakeTwoMixesThatChangeTheirPlacesAndTheirTracks()
    {
        await using var rig = await EditionRig.CreateAsync(_worker);
        await rig.WarmUpAsync();
        foreach (var (style, count) in new[] { ("инди-рок", 3), ("электроника", 2) })
        {
            for (var i = 0; i < 5; i++)
            {
                await rig.ArtistAsync($"{style} {i}", 14, i == 4 ? 0 : count, style);
            }
        }

        rig.At(3, 2, 12);
        await rig.Service.RunDueAsync(ahead: true);
        var states = (await rig.Store.StatesAsync()).Where(s => s.List == EditionCatalog.Mix).ToArray();
        Assert.That(states.Select(s => s.Title), Is.EqualTo(new[] { "Микс 1", "Микс 2" }));
        Assert.That(states[0].Subtitle, Does.StartWith("Инди-рок · инди-рок ").And.Contains(" и "));
        var today = (await rig.ShownAsync(EditionCatalog.Mix, 2))!;
        Assert.That(today.Rows, Is.Not.Empty.And.All.Matches<EditionRow>(r => r.Artist.StartsWith("электроника", StringComparison.Ordinal)));
        Assert.That(today.Rows, Has.Some.Matches<EditionRow>(r => r.Artist == "электроника 4"), "also what is played less");
        Assert.That(today.Rows.Zip(today.Rows.Skip(1)), Has.None.Matches<(EditionRow A, EditionRow B)>(p => p.A.Artist == p.B.Artist));

        rig.At(3, 3, 12);
        var tomorrow = (await rig.MakeAsync(EditionCatalog.Mix, 1))!;
        Assert.That(tomorrow.Day, Is.EqualTo(new DateOnly(2026, 3, 3)));
        Assert.That(tomorrow.Rows, Is.All.Matches<EditionRow>(r => r.Artist.StartsWith("электроника", StringComparison.Ordinal)));
        Assert.That(EditionRig.Tracks(tomorrow).Intersect(EditionRig.Tracks(today)), Is.Empty);
    }

    [TestCase(true)]
    [TestCase(false)]
    public async Task TastesTheTagsAndTheGraphJoinAreSplitByTheirKindAndASmallKindStaysOut(bool firstWeeks)
    {
        // Rap and dubstep share a tag and their artists are connected; two jazz artists are too few for a mix of their own.
        await using var rig = await EditionRig.CreateAsync(_worker);
        if (!firstWeeks)
        {
            await rig.WarmUpAsync();
        }

        var artists = new Dictionary<string, List<long>>();
        foreach (var (tag, count) in new[] { ("рэп", 4), ("дабстеп", 4), ("джаз", 2) })
        {
            artists[tag] = [];
            for (var i = 0; i < count; i++)
            {
                var name = $"{tag} {i}";
                await rig.Taste.ArtistAsync(name, ArtistGraphTests.Mbid(artists.Count * 10 + i));
                for (var j = 0; j < 10; j++)
                {
                    var track = await rig.Taste.TrackAsync($"{name} {j}", name, [tag, "музыка"]);
                    await rig.Taste.ListenAsync(track, ago: TimeSpan.FromDays(2 + j % 3));
                    artists[tag].Add(track);
                }
            }
        }

        await ArtistGraphTests.EdgeAsync(rig.Taste, [.. Enumerable.Range(0, 4).SelectMany(i => Enumerable.Range(0, 4).Select(j =>
            new ArtistEdge(ArtistGraph.Node(ArtistGraphTests.Mbid(10 + i)), ArtistGraph.Node(ArtistGraphTests.Mbid(20 + j)), ArtistEdgeKind.Similar, 0.9)))]);
        rig.At(3, 2, 12);
        await rig.Service.RunDueAsync(ahead: true);

        var kinds = new List<string>();
        foreach (var state in await MixesAsync(rig))
        {
            var tracks = EditionRig.Tracks(await rig.Store.OpenAsync(state.IssueId!.Value));
            var kind = artists.Single(a => a.Value.Contains(tracks[0])).Key;
            Assert.That(tracks, Is.SubsetOf(artists[kind]), state.Title);
            Assert.That(state.ColdStart, Is.EqualTo(firstWeeks));
            kinds.Add(kind);
        }

        Assert.That(kinds, Is.EquivalentTo(new[] { "рэп", "дабстеп" }));
    }

    [Test]
    public async Task ASmallCollectionHasNoMixes()
    {
        await using var rig = await EditionRig.CreateAsync(_worker);
        await rig.ArtistAsync("А", 10, listens: 1, style: "рок");
        await rig.Service.RunDueAsync(ahead: true);

        Assert.That((await rig.Store.StateAsync(EditionCatalog.Mix, 0)).Hint, Is.EqualTo(EditionHint.SmallCollection));
    }

    [Test]
    public async Task InTheFirstWeeksTheCollectionSpeaksForTheTaste()
    {
        await using var rig = await EditionRig.CreateAsync(_worker);
        for (var i = 0; i < 4; i++)
        {
            await rig.ArtistAsync("Много " + i, 15, style: "рок");
        }

        await rig.ArtistAsync("Мало", 1, style: "рок");
        await rig.WarmUpAsync(60);

        var mix = (await rig.MakeAsync(EditionCatalog.Mix, 1))!;
        Assert.That(mix.ColdStart, Is.True);
        Assert.That(mix.Rows[0].Artist, Does.StartWith("Много"));
        Assert.That(mix.Rows[0].Reason!.Kind, Is.EqualTo(ExplanationKind.InCollection));

        await rig.WarmUpAsync(140);
        rig.At(3, 2, 12);
        Assert.That((await rig.MakeAsync(EditionCatalog.OnRepeat))!.ColdStart, Is.False, "200 listens");
    }

    [Test]
    public async Task LessLikeThisLeavesTheEditionAloneAndTheTrackOutOfTheNextOnes()
    {
        await using var rig = await EditionRig.CreateAsync(_worker);
        var tracks = await rig.ArtistAsync("А", 2, listens: 3);
        tracks.AddRange(await rig.ArtistAsync("Б", 2, listens: 3));
        var edition = (await rig.MakeAsync(EditionCatalog.OnRepeat))!;
        Assert.That(EditionRig.Tracks(edition), Does.Contain(tracks[0]));

        await rig.Taste.Reactions.ReactAsync(tracks[0], TasteReaction.LessLike, RecommendationSurfaces.OnRepeat);
        var frozen = (await rig.Store.OpenAsync(edition.Id))!;
        Assert.That(EditionRig.Tracks(frozen), Is.EqualTo(EditionRig.Tracks(edition)), "the edition is frozen");
        Assert.That(frozen.Rows.Where(r => r.Disliked).Select(r => r.TrackId), Is.EqualTo(new long?[] { tracks[0] }), "its row says so");

        rig.At(3, 2, 12);
        Assert.That(EditionRig.Tracks(await rig.MakeAsync(EditionCatalog.OnRepeat)), Is.Not.Empty.And.None.EqualTo(tracks[0]));
    }

    [Test]
    public async Task ATrackDislikedBeforeAnEditionThatIsAlreadyMadeComesOutIsNotInIt()
    {
        await using var rig = await EditionRig.CreateAsync(_worker);
        var tracks = await rig.ArtistAsync("А", 2, listens: 3);
        tracks.AddRange(await rig.ArtistAsync("Б", 2, listens: 3));
        rig.At(3, 2, 3, 30);
        await rig.Service.RunDueAsync(ahead: true);
        var issue = rig.Taste.Library.Read(c => c.Scalar<long>("SELECT id FROM generated_issue WHERE generator = 'on_repeat' ORDER BY issue_date DESC LIMIT 1"));
        Assert.That(EditionRig.Tracks(await rig.Store.OpenAsync(issue)), Does.Contain(tracks[0]), "made ahead");

        var said = await rig.Taste.Reactions.ToggleAsync(tracks[0], TasteReaction.LessLike, RecommendationSurfaces.Mix);
        rig.At(3, 2, 5);
        Assert.That(EditionRig.Tracks(await rig.Store.OpenAsync(issue)), Is.Not.Empty.And.None.EqualTo(tracks[0]));

        await rig.Taste.Reactions.UndoAsync(said!);
        Assert.That((await rig.Store.OpenAsync(issue))!.Rows, Has.One.Matches<EditionRow>(r => r.TrackId == tracks[0] && !r.Disliked), "taken back");
    }

    [Test]
    public async Task AnImportedListenCountsAsHeardOnlyWithAKnownShareOfMoreThanHalf()
    {
        await using var rig = await EditionRig.CreateAsync(_worker);
        var unknown = await rig.Taste.TrackAsync("Unknown Length", "Band A", durationMs: 0);
        var half = await rig.Taste.TrackAsync("Exactly Half", "Band B", durationMs: 200_000);
        var more = await rig.Taste.TrackAsync("More Than Half", "Band C", durationMs: 200_000);
        var minutes = await rig.Taste.TrackAsync("Four Minutes", "Band D", durationMs: 900_000);
        await rig.Writer.ExecuteAsync(c => c.Execute("UPDATE recording SET duration_ms = NULL WHERE id = (SELECT recording_id FROM track WHERE id = @id); UPDATE file SET duration_ms = NULL WHERE path = '/x/' || @id || '.mp3'",
            ("@id", unknown)));
        static string Listen(string title, string artist, int played) =>
            $$"""{"ts":"2026-02-01T00:00:00Z","ms_played":{{played}},"reason_end":"trackdone","master_metadata_track_name":"{{title}}","master_metadata_album_artist_name":"{{artist}}"}""";
        await ImportAsync(rig, $"[{Listen("Unknown Length", "Band A", 180_000)},{Listen("Exactly Half", "Band B", 100_000)},{Listen("More Than Half", "Band C", 100_001)},{Listen("Four Minutes", "Band D", 240_001)}]");
        Assert.That(rig.Count("SELECT count(*) FROM play_event WHERE surface_type = 'import' AND end_reason = 'completed'"), Is.EqualTo(4), "the export calls all of them completed");

        Assert.That(EditionRig.Tracks(await rig.MakeAsync(EditionCatalog.Discoveries)), Is.EquivalentTo(new[] { unknown, half }));
        Assert.That(EditionRig.Tracks(await rig.ShownAsync(EditionCatalog.OnRepeat)), Is.EquivalentTo(new[] { more, minutes }));
        var pool = rig.Taste.Library.Read(c => PocketMusic.Core.Recommendations.Ranking.RankingData.Read(c, rig.Taste.Now.ToUnixTimeMilliseconds(), TimeSpan.Zero)).Pool;
        Assert.That(pool.Where(t => t.Heard).Select(t => t.TrackId), Is.EquivalentTo(new[] { more, minutes }), "every recommendation agrees");
    }

    [Test]
    public async Task DiscoveriesThatWereTouchedButNotHeardDoNotMakeTheSameEditionAgain()
    {
        await using var rig = await EditionRig.CreateAsync(_worker);
        var tracks = new List<long>();
        for (var i = 0; i < 20; i++)
        {
            tracks.Add(await rig.Taste.TrackAsync("Новая " + i, "Исполнитель " + i));
        }

        Assert.That(EditionRig.Tracks(await rig.MakeAsync(EditionCatalog.Discoveries)), Is.EquivalentTo(tracks));
        rig.At(3, 1, 15);
        foreach (var track in tracks)
        {
            await rig.Taste.SkipAsync(track, surface: RecommendationSurfaces.WeeklyDiscoveries);
        }

        rig.At(3, 2, 12);
        await rig.Service.RunDueAsync(ahead: true);
        Assert.That((await rig.Store.StateAsync(EditionCatalog.Discoveries, 0)).Hint, Is.EqualTo(EditionHint.OfferedRecently), "all twenty stood in the last edition");

        for (var i = 0; i < 4; i++)
        {
            tracks.Add(await rig.Taste.TrackAsync("Ещё " + i, "Другой " + i));
        }

        rig.At(3, 9, 12);
        var third = EditionRig.Tracks(await rig.MakeAsync(EditionCatalog.Discoveries));
        Assert.That(third, Is.EquivalentTo(tracks), "the edition right before was none");
        rig.At(3, 10, 12);
        for (var i = 0; i < 4; i++)
        {
            tracks.Add(await rig.Taste.TrackAsync("Новейшая " + i, "Третий " + i));
        }

        foreach (var track in third)
        {
            await rig.Taste.SkipAsync(track, surface: RecommendationSurfaces.WeeklyDiscoveries);
        }

        rig.At(3, 16, 12);
        var fourth = EditionRig.Tracks(await rig.MakeAsync(EditionCatalog.Discoveries));
        Assert.That(fourth.Except(third), Has.Exactly(4).Items);
        Assert.That(fourth.Intersect(third).Count(), Is.LessThanOrEqualTo(fourth.Length / 2));
    }

    [Test]
    public async Task ADiscoveryThatWasRecognisedSinceStillRests()
    {
        await using var rig = await EditionRig.CreateAsync(_worker);
        for (var i = 0; i < 40; i++)
        {
            await rig.Taste.TrackAsync("Новая " + i, "Исполнитель " + i);
        }

        var first = EditionRig.Tracks(await rig.MakeAsync(EditionCatalog.Discoveries));
        await rig.Writer.ExecuteAsync(c =>
        {
            // The same track under another recording, as after AcoustID.
            var recording = c.Insert("INSERT INTO recording (title, duration_ms) VALUES ('Узнанная', 200000)");
            c.Execute("INSERT INTO recording_artist (recording_id, artist_id) SELECT @new, artist_id FROM recording_artist WHERE recording_id = (SELECT recording_id FROM track WHERE id = @id)",
                ("@new", recording), ("@id", first[0]));
            c.Execute("UPDATE track SET recording_id = @new WHERE id = @id", ("@new", recording), ("@id", first[0]));
        });

        rig.At(3, 2, 12);
        Assert.That(EditionRig.Tracks(await rig.MakeAsync(EditionCatalog.Discoveries)), Has.Length.EqualTo(10).And.None.EqualTo(first[0]));
    }

    [Test]
    public async Task TheSameCollectionIsOrderedByItsArtistsBeforeTwoHundredListensAndByTheTasteAfter()
    {
        await using var rig = await EditionRig.CreateAsync(_worker);

        // Four tracks of the artist the collection has most of, each loved a little; one track of another who is loved much more.
        var many = await rig.ArtistAsync("Много", 4, listens: 1, firstDaysAgo: 10);
        var dear = (await rig.ArtistAsync("Дорогой", 1, listens: 8, firstDaysAgo: 10)).Single();
        var liked = many.Append(dear).ToList();
        for (var i = 0; i < 8; i++)
        {
            liked.AddRange(await rig.ArtistAsync("Ещё " + i, 1, listens: 1, firstDaysAgo: 10));
        }

        foreach (var track in liked)
        {
            await rig.Taste.LikeAsync(track, TimeSpan.FromDays(track == dear ? 1 : 300));
        }

        await rig.WarmUpAsync(170);
        rig.At(3, 4, 12);
        var cold = (await rig.MakeAsync(EditionCatalog.FavoritesMix))!;
        Assert.That(cold.ColdStart, Is.True);
        Assert.That(many, Does.Contain(EditionRig.Tracks(cold)[0]), "the artist the collection has most of");

        // Ten listens more come from another service.
        await rig.Writer.ExecuteAsync(c => c.Execute(
            """
            INSERT INTO play_event (track_id, recording_id, session_id, started_at_utc, tz_offset_min, ended_at_utc, duration_ms, played_ms, max_pos_ms, end_reason,
                surface_type, initiated_by, route, last_checkpoint_at_utc, counted)
            SELECT e.track_id, e.recording_id, 'import', e.started_at_utc - 1000000, 0, e.ended_at_utc - 1000000, e.duration_ms, e.played_ms, e.max_pos_ms, 'completed', 'import', 'user', 'unknown',
                e.started_at_utc - 1000000, 0 FROM play_event e WHERE e.session_id = 'warm' LIMIT 10
            """));
        rig.At(3, 11, 12);
        await rig.Writer.ExecuteAsync(c => c.Execute("DELETE FROM generated_issue WHERE generator = 'favorites_mix'"));
        var warm = (await rig.MakeAsync(EditionCatalog.FavoritesMix))!;
        Assert.That(warm.ColdStart, Is.False, "200 with the imported ones");
        Assert.That(EditionRig.Tracks(warm).First(t => liked.Contains(t)), Is.EqualTo(dear), "the one that is loved most");
    }

    [Test]
    public async Task ForgottenFavoritesOfTheFirstWeeksAreOrderedByTheArtistsOfTheCollection()
    {
        await using var rig = await EditionRig.CreateAsync(_worker);
        var dear = (await rig.ArtistAsync("Дорогой", 1, listens: 12, firstDaysAgo: 120)).Single();
        var many = await rig.ArtistAsync("Много", 4, listens: 3, firstDaysAgo: 120);
        for (var i = 0; i < 8; i++)
        {
            await rig.ArtistAsync("Ещё " + i, 1, listens: 3, firstDaysAgo: 120);
        }

        var edition = (await rig.MakeAsync(EditionCatalog.ForgottenFavorites))!;

        Assert.That(edition.ColdStart, Is.True);
        Assert.That(many, Does.Contain(EditionRig.Tracks(edition)[0]));
        Assert.That(edition.Rows.Select(r => r.Reason!.Kind), Is.All.EqualTo(ExplanationKind.LongSilent));

        await rig.WarmUpAsync();
        rig.At(3, 8, 12);
        await rig.Writer.ExecuteAsync(c => c.Execute("DELETE FROM generated_issue WHERE generator = 'forgotten_favorites'"));
        Assert.That(EditionRig.Tracks(await rig.MakeAsync(EditionCatalog.ForgottenFavorites))[0], Is.EqualTo(dear));
    }

    [Test]
    public async Task OnRepeatIsFullAlsoWhenOneArtistSoundsMoreThanAllTheOthers()
    {
        await using var rig = await EditionRig.CreateAsync(_worker);
        await rig.ArtistAsync("Любимец", 70, listens: 2);
        for (var i = 0; i < 10; i++)
        {
            await rig.ArtistAsync("Другой " + i, 4, listens: 1, firstDaysAgo: 20);
        }

        var edition = (await rig.MakeAsync(EditionCatalog.OnRepeat))!;

        Assert.That(edition.Rows, Has.Count.EqualTo(30));
        Assert.That(edition.Rows.Count(r => r.Artist == "Любимец"), Is.EqualTo(4));
    }

    [TestCase(30, 25)]
    [TestCase(12, 8)]
    public async Task FavoritesHoldTwentyFiveWhenThereAreSoMany(int loved, int expected)
    {
        await using var rig = await EditionRig.CreateAsync(_worker);
        for (var i = 0; i < loved; i++)
        {
            foreach (var track in await rig.ArtistAsync("Исполнитель " + i, 1, listens: 1))
            {
                await rig.Taste.LikeAsync(track);
            }
        }

        Assert.That((await rig.MakeAsync(EditionCatalog.FavoritesMix))!.Rows, Has.Count.EqualTo(expected));
    }

    [Test]
    public async Task TheTasteOfTheMonthIsWhatWasSaidInItAndNothingElse()
    {
        await using var rig = await EditionRig.CreateAsync(_worker);
        await rig.ArtistAsync("Давний", 5, listens: 40, style: "рок", firstDaysAgo: 100);
        for (var i = 0; i < 40; i++)
        {
            await rig.Taste.TrackAsync("Рок " + i, "Рокер " + i, ["рок"]);
        }

        var answered = await rig.Taste.ArtistAsync("Недавний");
        var expected = new[] { await rig.Taste.TrackAsync("Джаз 1", "Недавний", ["джаз"]), await rig.Taste.TrackAsync("Джаз 2", "Недавний", ["джаз"]) };

        // Nobody listened in the last weeks: the one thing said is about an artist.
        await rig.Writer.ExecuteAsync(c => c.Execute(
            """
            INSERT INTO taste_signal (action_id, target_type, target_id, kind, created_at_utc, surface) VALUES ('a', 'artist', @artist, 'more_like', @at, 'test');
            """, ("@artist", answered), ("@at", (rig.Taste.Now - TimeSpan.FromDays(3)).ToUnixTimeMilliseconds())));
        var profile = await rig.Taste.Affinities.LoadAsync();
        var data = rig.Taste.Library.Read(c => EditionData.Read(c, rig.Taste.Now.ToUnixTimeMilliseconds(), TimeSpan.Zero, profile, ArtistGraphStore.Load(c, false), RecommendationSettings.Read(rig.Taste.Settings), hasModel: true));
        Assert.That(profile.Style("рок").Value, Is.GreaterThan(0.7), "loved for long");
        Assert.That(data.Lately.Style("рок").Value, Is.EqualTo(0.5), "and not a word about it in four weeks");
        Assert.That(data.Lately.Artist(answered).Value, Is.GreaterThan(0.5));

        var edition = (await rig.MakeAsync(EditionCatalog.Discoveries))!;
        Assert.That(edition.ColdStart, Is.False);
        Assert.That(EditionRig.Tracks(edition), Is.SupersetOf(expected));
        Assert.That(expected, Does.Contain(EditionRig.Tracks(edition)[0]), "the artist of the answer comes first");
    }

    [Test]
    public async Task SixTastesMakeSixMixesOfSevenFamiliarToThree()
    {
        await using var rig = await EditionRig.CreateAsync(_worker);
        await rig.WarmUpAsync();
        string[] styles = ["рок", "джаз", "техно", "фолк", "метал", "соул"];
        foreach (var style in styles)
        {
            for (var i = 0; i < 12; i++)
            {
                await rig.ArtistAsync($"{style} {i}", i < 8 ? 14 : 10, i < 8 ? 1 : 0, style);
            }
        }

        rig.At(3, 2, 12);
        await rig.Service.RunDueAsync(ahead: true);
        var states = (await rig.Store.StatesAsync()).Where(s => s.List == EditionCatalog.Mix).ToArray();
        Assert.That(states.Select(s => s.Title), Is.EqualTo(new[] { "Микс 1", "Микс 2", "Микс 3", "Микс 4", "Микс 5", "Микс 6" }));
        Assert.That(states.Select(s => s.Subtitle), Is.All.Matches("^\\w+ · .+, .+ и .+$"));
        var first = new Dictionary<int, Edition>();
        foreach (var state in states)
        {
            var mix = first[state.Slot] = (await rig.Store.OpenAsync(state.IssueId!.Value))!;
            Assert.That(mix.Rows, Has.Count.EqualTo(50));
            Assert.That(mix.Rows.Select(r => r.Artist.Split(' ')[0]).Distinct().ToArray(), Has.Length.EqualTo(1), "one taste");
            Assert.That(mix.Rows.Count(IsFamiliar), Is.EqualTo(35), state.Title);
        }

        rig.At(3, 3, 12);
        await rig.Service.RunDueAsync(ahead: true);
        var held = first.Values.SelectMany(EditionRig.Tracks).ToHashSet();
        for (var slot = 1; slot <= 6; slot++)
        {
            var mix = (await rig.ShownAsync(EditionCatalog.Mix, slot))!;
            Assert.That(mix.Rows.Select(r => r.Artist.Split(' ')[0]).Distinct().Single(), Is.Not.EqualTo(first[slot].Rows[0].Artist.Split(' ')[0]), "another taste stands here");
            Assert.That(mix.Rows.Count(IsFamiliar), Is.InRange(mix.Rows.Count * 65 / 100, mix.Rows.Count * 75 / 100), mix.Title + " the next day");
            Assert.That(EditionRig.Tracks(mix).Intersect(held), Is.Empty, mix.Title);
        }

        static bool IsFamiliar(EditionRow row) => int.Parse(row.Artist.Split(' ')[1]) < 8;
    }

    [Test]
    public async Task SmallTastesGiveNewMixesEveryDayInOtherPlaces()
    {
        await using var rig = await EditionRig.CreateAsync(_worker);
        await rig.WarmUpAsync();
        foreach (var style in new[] { "рок", "джаз", "техно" })
        {
            for (var i = 0; i < 6; i++)
            {
                await rig.ArtistAsync($"{style} {i}", 8, i < 4 ? 2 : 0, style);
            }
        }

        var days = new List<Edition[]>();
        for (var day = 2; day <= 7; day++)
        {
            rig.At(3, day, 12);
            await rig.Service.RunDueAsync(ahead: true);
            var states = await MixesAsync(rig);
            days.Add(await Task.WhenAll(states.Select(async s => (await rig.Store.OpenAsync(s.IssueId!.Value))!)));
            Assert.That(states.Select(s => s.Day).Distinct().Count(), Is.EqualTo(1), "all the mixes are of one run");
        }

        Assert.That(days.Select(d => d.Length), Is.All.EqualTo(3));
        for (var i = 1; i < days.Count; i++)
        {
            Assert.That(days[i].SelectMany(EditionRig.Tracks).Intersect(days[i - 1].SelectMany(EditionRig.Tracks)), Is.Empty, $"day {i}");
            Assert.That(days[i].Zip(days[i - 1]).Count(p => Taste(p.First) == Taste(p.Second)), Is.Zero, $"places of day {i}");
        }

        static string Taste(Edition mix) => mix.Rows[0].Artist.Split(' ')[0];
    }

    [Test]
    public async Task MusicThatIsPlayedAndSkippedMuchStillHasItsMix()
    {
        await using var rig = await EditionRig.CreateAsync(_worker);
        await rig.WarmUpAsync();
        for (var i = 0; i < 6; i++)
        {
            await rig.ArtistAsync($"рок {i}", 8, 1, "рок");
            foreach (var track in await rig.ArtistAsync($"рэп {i}", 8, 0, "рэп"))
            {
                await rig.Taste.SkipAsync(track, ago: TimeSpan.FromDays(3));
            }
        }

        rig.At(3, 2, 12);
        await rig.Service.RunDueAsync(ahead: true);

        Assert.That((await MixesAsync(rig)).Select(s => s.Subtitle!.Split(' ')[0]), Is.EquivalentTo(new[] { "Рок", "Рэп" }));
    }

    // Five artists of rap, ten tracks each.
    private static async Task RapAsync(EditionRig rig)
    {
        for (var i = 0; i < 5; i++)
        {
            await rig.ArtistAsync("Рэпер " + i, 10, style: "рэп");
        }
    }

    private static async Task<EditionState[]> MixesAsync(EditionRig rig) =>
        (await rig.Store.StatesAsync()).Where(s => s.List == EditionCatalog.Mix && s.IssueId is not null).ToArray();

    private static async Task<List<long>> SchokkAsync(EditionRig rig, int tracks, int ofRap)
    {
        var result = new List<long>();
        for (var i = 0; i < tracks; i++)
        {
            result.Add(await rig.Taste.TrackAsync("SCHOKK " + i, "SCHOKK", [i < ofRap ? "рэп" : "баттл-рэп"]));
        }

        return result;
    }

    [Test]
    public async Task AnArtistWithoutConnectionsMakesNoMixAndTheOthersComeOutAsUsual()
    {
        await using var rig = await EditionRig.CreateAsync(_worker);
        await RapAsync(rig);
        var schokk = await SchokkAsync(rig, 40, ofRap: 0);

        await rig.Service.RunDueAsync(ahead: true);
        var mixes = await MixesAsync(rig);

        Assert.That(mixes.Select(s => s.Title), Is.EqualTo(new[] { "Микс 1" }));
        Assert.That(mixes[0].Subtitle, Does.StartWith("Рэп · ").And.Not.Contains("SCHOKK"));
        Assert.That(EditionRig.Tracks(await rig.Store.OpenAsync(mixes[0].IssueId!.Value)), Is.Not.Empty.And.None.Matches<long>(schokk.Contains));
    }

    [Test]
    public async Task AnArtistWithAStyleOfAClusterJoinsItsMixAndItsTracksStandApart()
    {
        await using var rig = await EditionRig.CreateAsync(_worker);
        await RapAsync(rig);
        var schokk = await SchokkAsync(rig, 40, ofRap: 1);

        await rig.Service.RunDueAsync(ahead: true);
        var mixes = await MixesAsync(rig);

        Assert.That(mixes, Has.Length.EqualTo(1), "no mix of one artist");
        Assert.That(mixes[0].Subtitle, Does.Match("^Рэп · SCHOKK, Рэпер \\d и Рэпер \\d$"), "the three main artists of the joined cluster");
        var mix = (await rig.Store.OpenAsync(mixes[0].IssueId!.Value))!;
        Assert.That(mix.Rows, Has.Count.GreaterThanOrEqualTo(EditionGenerators.MixMinimum));
        Assert.That(EditionRig.Tracks(mix), Has.Some.Matches<long>(schokk.Contains));
        Assert.That(mix.Rows.Zip(mix.Rows.Skip(1)), Has.None.Matches<(EditionRow A, EditionRow B)>(p => p.A.Artist == "SCHOKK" && p.B.Artist == "SCHOKK"));
    }

    [Test]
    public void ASmallClusterJoinsTheMostConnectedSuitableOneOrIsLeftOut()
    {
        static ClusterArtist Artist(long id, string style, double weight = 1) => new(id, "artist:" + id, weight, new Dictionary<string, double> { [style] = 1 });
        IReadOnlyList<ClusterArtist> rap = [Artist(1, "рэп"), Artist(2, "рэп"), Artist(3, "рэп")];
        IReadOnlyList<ClusterArtist> rock = [Artist(11, "рок"), Artist(12, "рок"), Artist(13, "рок")];
        IReadOnlyList<ClusterArtist> lonely = [Artist(20, "баттл-рэп", 40)];
        IReadOnlyList<ClusterArtist> linked = [Artist(30, "шансон")];
        IReadOnlyList<ClusterArtist> bridged = [Artist(40, "фолк")];
        var graph = new ArtistGraph([new ArtistEdge("artist:30", "artist:12", ArtistEdgeKind.Similar, 0.8), new ArtistEdge("artist:40", "artist:30", ArtistEdgeKind.Similar, 0.8)]);

        var groups = TasteClusters.Gather([lonely, rap, rock, linked, bridged], g => g.Count >= 3, graph);

        Assert.That(groups.Select(g => g.Select(a => a.Id).Order()), Is.EqualTo(new[] { new long[] { 11, 12, 13, 30, 40 }, [1, 2, 3] }),
            "the one of the graph joins rock, the next one joins it through the first; the one without a connection is left out");
        var again = TasteClusters.Gather([lonely, rap, rock, linked, bridged], g => g.Count >= 3, graph);
        Assert.That(again.Select(g => g.Select(a => a.Id)), Is.EqualTo(groups.Select(g => g.Select(a => a.Id))), "the same data, the same groups");

        var withStyle = TasteClusters.Gather([[Artist(20, "рэп", 40)], rap, rock], g => g.Count >= 3, graph);
        Assert.That(withStyle[0].Select(a => a.Id), Is.EqualTo(new long[] { 20, 1, 2, 3 }), "a shared style is a connection; the heaviest artist comes first");
    }

    [Test]
    public void ACollaboratorCountsAgainstTheQuotaOfAClusterAsInTheMix()
    {
        static TrackCandidate[] Tracks(int from, params long[] artists) => [.. Enumerable.Range(from, 10).Select(i => new TrackCandidate(i, i, artists))];

        // Thirty tracks of A, B and C by the first artist, but X sings on twenty of them and the mix takes ten of X.
        TrackCandidate[] cluster = [.. Tracks(100, 1, 9), .. Tracks(200, 2, 9), .. Tracks(300, 3)];

        Assert.That(EditionGenerators.FillsMix(cluster, EditionGenerators.MinClusterTracks), Is.False);
        Assert.That(EditionGenerators.FillsMix(cluster, 20), Is.True);
        Assert.That(EditionGenerators.FillsMix([.. Tracks(100, 1), .. Tracks(200, 2), .. Tracks(300, 3)], EditionGenerators.MinClusterTracks), Is.True);
    }

    [Test]
    public void AnArtistThatCarriesMoreOfTheTasteHoldsASmallClusterMoreStrongly()
    {
        static ClusterArtist Artist(long id, double weight) => new(id, "artist:" + id, weight, new Dictionary<string, double> { ["стиль " + id] = 1 });
        IReadOnlyList<ClusterArtist> loved = [Artist(1, 10), Artist(2, 1), Artist(3, 1)];
        IReadOnlyList<ClusterArtist> unloved = [Artist(11, 0), Artist(12, 0), Artist(13, 0)];

        // A weaker link to the loved artist and a stronger one to the unloved: weighed as the clusters are found, the loved one is nearer.
        var graph = new ArtistGraph([new ArtistEdge("artist:20", "artist:1", ArtistEdgeKind.Similar, 0.5), new ArtistEdge("artist:20", "artist:11", ArtistEdgeKind.Similar, 0.6)]);

        var groups = TasteClusters.Gather([loved, unloved, [Artist(20, 1)]], g => g.Count >= 3, graph);

        Assert.That(groups[0].Select(a => a.Id).Order(), Is.EqualTo(new long[] { 1, 2, 3, 20 }));
    }

    [TestCase(0)]
    [TestCase(4)]
    public async Task TheShortMixesOfTheFirstWeeksDoNotComeOut(int others)
    {
        await using var rig = await EditionRig.CreateAsync(_worker);
        await rig.ArtistAsync("SCHOKK", 40 - others, style: "баттл-рэп");
        for (var i = 0; i < others; i++)
        {
            await rig.ArtistAsync("Другой " + i, 1, style: "баттл-рэп");
        }

        for (var day = 1; day <= 2; day++)
        {
            rig.At(3, day + 1, 12);
            await rig.Service.RunDueAsync(ahead: true);
            Assert.That(await MixesAsync(rig), Is.Empty, $"day {day}: before, one track and then none");
            Assert.That((await rig.Store.StateAsync(EditionCatalog.Mix, 0)).Hint, Is.EqualTo(EditionHint.SmallCollection));
        }
    }

    [Test]
    public async Task AnArtistThatPrevailsLeavesAMixOfFifteenAndMoreWithItsTracksApart()
    {
        await using var rig = await EditionRig.CreateAsync(_worker);
        await rig.ArtistAsync("SCHOKK", 36, style: "рэп");
        for (var i = 0; i < 4; i++)
        {
            await rig.ArtistAsync("Рэпер " + i, 5, style: "рэп");
        }

        for (var day = 2; day <= 3; day++)
        {
            rig.At(3, day, 12);
            var mix = (await rig.MakeAsync(EditionCatalog.Mix, 1))!;
            Assert.That(mix.Rows, Has.Count.GreaterThanOrEqualTo(EditionGenerators.MixMinimum));
            Assert.That(mix.Rows[0].Artist, Is.EqualTo("SCHOKK"), "the artist the collection has most of ranks first");
            Assert.That(mix.Rows.Zip(mix.Rows.Skip(1)), Has.None.Matches<(EditionRow A, EditionRow B)>(p => p.A.Artist == p.B.Artist));
        }
    }

    [Test]
    public async Task AMixNobodyPlaysDoesNotTakeTurnsWithTheOneOfTwoDaysBefore()
    {
        await using var rig = await EditionRig.CreateAsync(_worker);
        await rig.WarmUpAsync();
        for (var i = 0; i < 24; i++)
        {
            await rig.ArtistAsync("Рокер " + i, 9, i < 16 ? 1 : 0, "рок");
        }

        var days = new List<(long[] Tracks, string Card)>();
        for (var day = 2; day <= 6; day++)
        {
            rig.At(3, day, 12);
            var mix = (await rig.MakeAsync(EditionCatalog.Mix, 1))!;
            Assert.That(mix.Rows, Has.Count.EqualTo(50));
            var named = mix.Subtitle!.Split(" · ")[1].Split([", ", " и "], StringSplitOptions.None);
            Assert.That(named, Has.Length.EqualTo(3).And.SubsetOf(mix.Rows.Select(r => r.Artist)), "the card names artists of the edition itself");
            days.Add((EditionRig.Tracks(mix), mix.Subtitle));
        }

        for (var i = 2; i < days.Count; i++)
        {
            Assert.That(days[i].Tracks.Intersect(days[i - 1].Tracks).Count(), Is.LessThanOrEqualTo(15));
            Assert.That(days[i].Tracks.Intersect(days[i - 2].Tracks).Count(), Is.LessThanOrEqualTo(25), "the edition before the last one is not forgotten");
        }

        Assert.That(days.Select(d => d.Tracks[0]).Distinct().ToArray(), Has.Length.EqualTo(days.Count), "each day begins with another track");
        Assert.That(days.Zip(days.Skip(1)), Has.None.Matches<((long[], string Card) A, (long[], string Card) B)>(p => p.A.Card == p.B.Card));
        Assert.That(days.SelectMany(d => d.Tracks).Distinct().Count(), Is.GreaterThan(130), "before, 85 tracks took turns");
    }

    [Test]
    public async Task TheSameDataGiveTheSameMixes()
    {
        var made = new List<(string?, long[])[]>();
        for (var run = 0; run < 2; run++)
        {
            await using var rig = await EditionRig.CreateAsync(_worker);
            await RapAsync(rig);
            await SchokkAsync(rig, 40, ofRap: 1);
            for (var i = 0; i < 4; i++)
            {
                await rig.ArtistAsync("Рокер " + i, 12, style: "рок");
            }

            await rig.Service.RunDueAsync(ahead: true);
            var mixes = new List<(string?, long[])>();
            foreach (var state in await MixesAsync(rig))
            {
                mixes.Add((state.Subtitle, EditionRig.Tracks(await rig.Store.OpenAsync(state.IssueId!.Value))));
            }

            made.Add([.. mixes]);
        }

        Assert.That(made[0], Has.Length.EqualTo(2));
        Assert.That(made[1].Select(m => m.Item1), Is.EqualTo(made[0].Select(m => m.Item1)));
        Assert.That(made[1].Select(m => m.Item2), Is.EqualTo(made[0].Select(m => m.Item2)));
    }

    private static async Task ImportAsync(EditionRig rig, string json)
    {
        var library = rig.Taste.Library;
        var service = new HistoryImportService(library.Database, library.Writer, new IdleImportNetworkFactory(), library.Log.For<HistoryImportService>(),
            new PocketMusic.Core.Acquisition.WishlistStore(library.Writer, library.Time));
        var path = Path.Combine(library.Root, "Streaming_History_Audio_x.json");
        await File.WriteAllTextAsync(path, json);
        await service.ApplyAsync(await service.PlanAsync(await service.ReadAsync(path, null, null, default)), ImportSwitches.Default);
    }

    private static class PlayEndReasonOf
    {
        internal const PocketMusic.Core.Playback.Journal.PlayEndReason Skip = PocketMusic.Core.Playback.Journal.PlayEndReason.SkipNext;
    }
}
