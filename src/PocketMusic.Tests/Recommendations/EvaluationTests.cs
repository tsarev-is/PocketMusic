using Microsoft.Extensions.Logging.Abstractions;
using PocketMusic.Core.Acquisition;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Playback.Journal;
using PocketMusic.Core.Recommendations;
using PocketMusic.Core.Recommendations.Control;
using PocketMusic.Core.Recommendations.Evaluation;
using PocketMusic.Core.Recommendations.Explanations;
using PocketMusic.Core.Recommendations.Signals;
using PocketMusic.Core.Recommendations.Stats;
using PocketMusic.Tests.Acquisition;
using PocketMusic.Tests.Search;

namespace PocketMusic.Tests.Recommendations;

/// <summary>
/// The journal of shown recommendations, the popularity, the weekly measures and the comparison with the baseline.
/// </summary>
public sealed class EvaluationTests
{
    [Test]
    public async Task AnExposureKeepsWhatWasShownAndWhatTheOwnerDid()
    {
        await using var rig = await TasteRig.CreateAsync();
        await rig.TrackAsync("Песня", "Группа");
        var ranked = (await rig.AskAsync()).Tracks.Single();
        var id = (await rig.Exposures.QueuedAsync("radio-1", RecommendationSurfaces.MyRadio, 7, [ExposureEntry.Of(ranked)])).Single();

        await rig.ListenAsync(ranked.Track.TrackId, automatic: true, surface: RecommendationSurfaces.MyRadio, exposure: id);
        await rig.LikeAsync(ranked.Track.TrackId);

        var row = rig.Library.Read(c => c.Query(
            "SELECT surface, position, candidate_source, score, components_json, reason_json, outcome, saved_at IS NOT NULL, excluded FROM exposure WHERE id = @id",
            r => (Surface: r.GetString(0), Position: r.GetInt32(1), Source: r.GetString(2), Score: r.GetDouble(3), Parts: r.GetString(4), Reason: r.GetString(5), Outcome: r.GetString(6),
                Saved: r.GetBoolean(7), Excluded: r.GetBoolean(8)), ("@id", id)).Single());
        Assert.Multiple(() =>
        {
            Assert.That((row.Surface, row.Position, row.Source, row.Outcome, row.Saved, row.Excluded), Is.EqualTo(("my_radio", 7, "library", "finished", true, false)));
            Assert.That(row.Score, Is.EqualTo(ranked.Score));
            Assert.That(row.Parts, Does.Contain("ContextFit"));
            Assert.That(Explanation.FromJson(row.Reason), Is.EqualTo(ranked.Reason));
        });
        Assert.That(await rig.Exposures.WhyAsync(id, null, ranked.Track.TrackId), Is.EqualTo((ranked.Reason, RecommendationSurfaces.MyRadio)));
        Assert.That(await rig.Exposures.WhyAsync(null, null, ranked.Track.TrackId), Is.Null, "a track the owner chose has no reason");
    }

    [Test]
    public async Task ReactionsMarkTheExposureAndUndoClearsTheMark()
    {
        await using var rig = await TasteRig.CreateAsync();
        var track = await rig.TrackAsync("Песня", "Группа");
        await rig.Exposures.QueuedAsync("radio-1", RecommendationSurfaces.MyRadio, 0, [new("library", 1, null, null, track)]);

        var less = await rig.Reactions.ReactAsync(track, TasteReaction.LessLike, "menu");
        Assert.That(rig.Library.Count("SELECT count(less_like_at) FROM exposure"), Is.EqualTo(1));
        await rig.Reactions.UndoAsync(less!);
        Assert.That(rig.Library.Count("SELECT count(less_like_at) FROM exposure"), Is.Zero);

        var never = await rig.Reactions.NeverAsync((await rig.Reactions.TargetsAsync(track))!.Artists[0], "menu", track);
        Assert.That(rig.Library.Count("SELECT count(never_at) FROM exposure"), Is.EqualTo(1));
        await rig.Reactions.UndoAsync(never);
        Assert.That(rig.Library.Count("SELECT count(never_at) FROM exposure"), Is.Zero);

        await rig.PlaylistAsync("Дорога", [track]);
        Assert.That(rig.Library.Count("SELECT count(saved_at) FROM exposure"), Is.EqualTo(1));
    }

    [Test]
    public async Task ASeenRowOfAListIsRecordedOncePerEdition()
    {
        await using var rig = await TasteRig.CreateAsync();
        var (seen, unseen) = (await rig.TrackAsync("Видимая", "А"), await rig.TrackAsync("Ниже экрана", "Б"));
        var list = await rig.PlaylistAsync("Микс 1", [seen, unseen], "generated", RecommendationSurfaces.Mix);
        var own = await rig.PlaylistAsync("Своё", [seen]);
        var reason = new Explanation(ExplanationKind.Exploring, Artist: "А");
        var entry = new ExposureEntry("library", 0.7, new(1, 1, 1, 1, 0, 1), reason, seen);
        await rig.Library.Writer.ExecuteAsync(c => c.Execute("UPDATE playlist_item SET reason_json = @reason, score_json = @score WHERE playlist_id = @id",
            ("@reason", reason.ToJson()), ("@score", entry.ScoreJson()), ("@id", list)));

        await rig.Exposures.ShownAsync(list, [seen]);
        await rig.Exposures.ShownAsync(list, [seen]);
        await rig.Exposures.ShownAsync(own, [seen]);

        Assert.That(rig.Library.Read(c => c.Query("SELECT track_id, surface, position, score, components_json IS NOT NULL FROM exposure",
            r => (r.GetInt64(0), r.GetString(1), r.GetInt32(2), r.GetDouble(3), r.GetBoolean(4)))), Is.EqualTo(new[] { (seen, RecommendationSurfaces.Mix, 0, 0.7, true) }));
        Assert.That(await rig.Exposures.WhyAsync(null, list, unseen), Is.EqualTo((reason, RecommendationSurfaces.Mix)));
        Assert.That(await rig.Exposures.WhyAsync(null, own, seen), Is.Null);

        // A listen from the list finds its exposure by itself.
        await rig.ListenAsync(seen, surface: "playlist", surfaceId: list.ToString(System.Globalization.CultureInfo.InvariantCulture));
        Assert.That(rig.Library.Count("SELECT count(*) FROM exposure WHERE outcome = 'finished'"), Is.EqualTo(1));

        await rig.Library.Writer.ExecuteAsync(c => c.Execute("UPDATE playlist SET modified_at = modified_at + 1 WHERE id = @id", ("@id", list)));
        await rig.Exposures.ShownAsync(list, [seen]);
        Assert.That(rig.Library.Count("SELECT count(*) FROM exposure"), Is.EqualTo(2), "the next edition is shown anew");
    }

    [Test]
    public async Task AnExposureOfASessionThatIsNotCountedStaysOutOfTheMeasures()
    {
        await using var rig = await TasteRig.CreateAsync();
        var track = await rig.TrackAsync("Песня", "Группа");
        var id = (await rig.Exposures.QueuedAsync("r", RecommendationSurfaces.MyRadio, 0, [new("library", 1, null, null, track)])).Single();
        await rig.ListenAsync(track, exposure: id, excluded: true, surface: RecommendationSurfaces.MyRadio, automatic: true);
        rig.Session.Set(true);
        await rig.Exposures.QueuedAsync("r", RecommendationSurfaces.MyRadio, 1, [new("library", 1, null, null, track)]);

        Assert.That(rig.Library.Count("SELECT count(*) FROM exposure WHERE excluded = 1"), Is.EqualTo(2));
        rig.Library.Time.Advance(TimeSpan.FromDays(1));
        await rig.Metrics.RunAsync();
        Assert.That(await rig.Metrics.LoadAsync(), Is.Empty);
    }

    [Test]
    public async Task ThePercentileOfACountStandsInsideItsSourceAndNoCountIsNoData()
    {
        await using var rig = await TasteRig.CreateAsync();
        var scale = new PopularityScale(rig.Library.Writer, NullLogger<PopularityScale>.Instance);
        await scale.ObserveAsync("YouTubeMusic", Enumerable.Range(1, 99).Select(i => i * 1000L).ToArray());
        await scale.ObserveAsync("SoundCloud", [5, 6, 7]);

        await rig.Exposures.QueuedAsync("d", RecommendationSurfaces.WeeklyDiscoveries, 0,
        [
            new("youtube", 1, null, null, ExternalItemId: 1, Popularity: new("YouTubeMusic", 10_000_000)),
            new("youtube", 1, null, null, ExternalItemId: 2, Popularity: new("YouTubeMusic", 10)),
            new("soulseek", 1, null, new(ExplanationKind.SimilarTo, "Исполнитель"), ExternalItemId: 3, Popularity: new("Soulseek", null)),
        ]);

        var rows = rig.Library.Read(c => c.Query("SELECT popularity_source, popularity_pct FROM exposure ORDER BY position", r => (r.GetString(0), r.GetDoubleOrNull(1))));
        Assert.That(rows[0].Item2, Is.GreaterThan(95));
        Assert.That(rows[1].Item2, Is.LessThan(5));
        Assert.That(rows[2], Is.EqualTo(("Soulseek", (double?)null)));
    }

    private sealed class Observer : IPopularityObserver
    {
        internal List<(string Source, long[] Counts)> Seen { get; } = [];

        public void Observe(string source, IReadOnlyCollection<long> counts) => Seen.Add((source, counts.ToArray()));
    }

    [Test]
    public async Task ASearchFillsTheScaleWithTheCountsItGotAnyway()
    {
        await using var rig = await TasteRig.CreateAsync();
        var source = new FakeSource { Results = _ => [Raws.Track("a", "Song", "Artist", popularity: 5000), Raws.Track("b", "Song two", "Artist"), Raws.Artist("c", "Artist")] };
        var observer = new Observer();

        await OnlineRig.RunAsync(OnlineRig.Create(rig.Library, [source], popularity: observer), "song");

        Assert.That(observer.Seen.SelectMany(s => s.Counts), Is.Not.Empty.And.All.EqualTo(5000));
        Assert.That(observer.Seen.Select(s => s.Source), Is.All.EqualTo("YouTubeMusic"));
    }

    [Test]
    public async Task TheWeekIsMeasuredForEverySurfaceWithLowDataMarked()
    {
        await using var rig = await TasteRig.CreateAsync();
        var tracks = new List<long>();
        for (var i = 0; i < 10; i++)
        {
            tracks.Add(await rig.TrackAsync("Песня " + i, "Группа " + i));
        }

        async Task<IReadOnlyList<long>> ShowAsync(string surface, int count) => await rig.Exposures.QueuedAsync(surface, surface, 0,
            Enumerable.Range(0, count).Select(i => new ExposureEntry("library", 1, null, null, tracks[i % 10])).ToArray());
        var radio = await ShowAsync(RecommendationSurfaces.MyRadio, 340);
        await ShowAsync(RecommendationSurfaces.ForgottenFavorites, 30);
        rig.Library.Time.Advance(TimeSpan.FromMinutes(10));
        await rig.SkipAsync(tracks[0], exposure: radio[0]);
        await rig.SkipAsync(tracks[1], exposure: radio[1]);
        for (var i = 2; i < 4; i++)
        {
            await rig.ListenAsync(tracks[i], automatic: true, surface: RecommendationSurfaces.MyRadio, exposure: radio[i]);
        }

        await rig.LikeAsync(tracks[2]);
        await rig.Reactions.ReactAsync(tracks[0], TasteReaction.LessLike, "menu");
        rig.Library.Time.Advance(TimeSpan.FromDays(1));

        await rig.Metrics.RunAsync();
        await rig.Metrics.RunAsync();

        var metrics = (await rig.Metrics.LoadAsync()).ToDictionary(m => m.Surface);
        Assert.That(metrics, Has.Count.EqualTo(2), "a second run on the same day replaces the first");
        var mine = metrics[RecommendationSurfaces.MyRadio];
        Assert.Multiple(() =>
        {
            Assert.That((mine.Shown, mine.Played, mine.LowData, mine.NewArtists), Is.EqualTo((340, 4, false, 1)));
            Assert.That(mine.EarlySkipShare, Is.EqualTo(0.5));
            Assert.That(mine.FinishedShare, Is.EqualTo(0.5));
            Assert.That(metrics.Values.Sum(m => m.Saved), Is.EqualTo(1));
            Assert.That(metrics.Values.Sum(m => m.Disliked), Is.EqualTo(1));
            Assert.That(metrics[RecommendationSurfaces.ForgottenFavorites].LowData, Is.True);
            Assert.That(metrics[RecommendationSurfaces.ForgottenFavorites].Shown, Is.EqualTo(30));
        });
    }

    [Test]
    public async Task TheRankingIsComparedWithTheFrequencyOfTheArtistAfterFourWeeks()
    {
        await using var rig = await TasteRig.CreateAsync();
        var favourite = new List<long>();
        for (var i = 0; i < 3; i++)
        {
            favourite.Add(await rig.TrackAsync("Любимая " + i, "Свои", ["Rock"]));
        }

        for (var i = 0; i < 40; i++)
        {
            await rig.TrackAsync("Фон " + i, "Фон " + i);
        }

        for (var day = 20; day >= 1; day--)
        {
            await rig.ListenAsync(favourite[day % 3], ago: TimeSpan.FromDays(day));
        }

        for (var day = 0; day < 7; day++)
        {
            await rig.Metrics.GuessAsync();
            rig.Library.Time.Advance(TimeSpan.FromHours(6));
            await rig.ListenAsync(favourite[day % 3]);
            rig.Library.Time.Advance(TimeSpan.FromHours(18));
        }

        await rig.Metrics.RunAsync();
        Assert.That((await rig.Metrics.LoadComparisonsAsync()).Single(), Has.Property("Enough").False.And.Property("Targets").Zero, "less than four weeks of history");

        await rig.ListenAsync(favourite[0], ago: TimeSpan.FromDays(40));
        var radio = await rig.RadioAsync();
        await rig.Metrics.RunAsync();
        await rig.Metrics.GuessAsync();

        var comparison = (await rig.Metrics.LoadComparisonsAsync()).Single();
        Assert.Multiple(() =>
        {
            Assert.That(comparison.Enough, Is.True);
            Assert.That(comparison.Targets, Is.InRange(6, 7));
            Assert.That(comparison.HitRateV1, Is.EqualTo(1));
            Assert.That(comparison.HitRateBaseline, Is.EqualTo(1));
        });
        Assert.That(await rig.RadioAsync(), Is.EqualTo(radio), "measuring changes no recommendation");
    }

    [Test]
    public async Task TheComparisonKeepsWhatWasKnownWhenItWasGuessed()
    {
        await using var rig = await TasteRig.CreateAsync();
        var often = new List<long>();
        for (var i = 0; i < 12; i++)
        {
            often.Add(await rig.TrackAsync("Частая " + i, "Частые"));
        }

        var never = await rig.TrackAsync("Исключённая", "Частые");
        var loved = await rig.TrackAsync("Любимая", "Редкие", ["Dream Pop"]);
        await rig.ListenAsync(often[0], ago: TimeSpan.FromDays(40));
        foreach (var track in often)
        {
            await rig.ListenAsync(track, 0.55, PlayEndReason.SeekAway, TimeSpan.FromDays(5));
        }

        await rig.LikeAsync(loved, TimeSpan.FromDays(20));
        await rig.Reactions.NeverAsync((await rig.Reactions.TargetsAsync(never))!.Track, "test");
        await rig.Metrics.GuessAsync();
        var order = rig.Library.Read(c => c.Query("SELECT v1, baseline FROM rec_guess", r => (V1: Ids(r.GetString(0)), Baseline: Ids(r.GetString(1))))).Single();
        Assert.That(order.V1, Is.EquivalentTo(order.Baseline), "both choose from the same tracks");
        Assert.That(order.V1, Has.No.Member(rig.Recording(never)), "«Никогда» holds for the guess too");
        Assert.That(order.V1[0], Is.EqualTo(rig.Recording(loved)));

        rig.Library.Time.Advance(TimeSpan.FromHours(6));
        await rig.ListenAsync(loved);
        await rig.ListenAsync(often[3]);
        rig.Library.Time.Advance(TimeSpan.FromDays(1));

        // What the owner changes later was not known then.
        await rig.Reactions.NeverAsync((await rig.Reactions.TargetsAsync(loved))!.Artists[0], "test");
        await rig.Settings.SetAsync(RecommendationSettings.Novelty, 100);
        await rig.Metrics.RunAsync();

        var comparison = (await rig.Metrics.LoadComparisonsAsync()).Single();
        Assert.That((comparison.Enough, comparison.Targets, comparison.HitsV1, comparison.HitsBaseline), Is.EqualTo((true, 2, 2, 1)),
            "the baseline puts every track of the usual artist before the loved one");

        static long[] Ids(string json) => System.Text.Json.JsonSerializer.Deserialize<long[]>(json)!;
    }

    [Test]
    public async Task AReplayKeepsTheFirstOutcomeOfAnExposure()
    {
        await using var rig = await TasteRig.CreateAsync();
        var track = await rig.TrackAsync("Песня", "Группа");
        var id = (await rig.Exposures.QueuedAsync("r", RecommendationSurfaces.MyRadio, 0, [new("library", 1, null, null, track)])).Single();

        // A call breaks the first listen off: it stands for the exposure only until the track is heard.
        await rig.ListenAsync(track, 0.2, PlayEndReason.Interrupted, exposure: id, ignore: SignalIgnoreReason.FocusLoss);
        Assert.That(Row(), Is.EqualTo(("partial", false)));
        var first = await rig.ListenAsync(track, exposure: id);
        Assert.That(Row(), Is.EqualTo(("finished", false)));
        var played = rig.Library.Count("SELECT played_at FROM exposure");

        rig.Library.Time.Advance(TimeSpan.FromHours(5));
        await rig.SkipAsync(track, exposure: id);
        await rig.ListenAsync(track, exposure: id, excluded: true);

        Assert.That(Row(), Is.EqualTo(("finished", false)), "what came later belongs to no exposure");
        Assert.That(rig.Library.Count("SELECT played_at FROM exposure"), Is.EqualTo(played));
        Assert.That(rig.Library.Count($"SELECT started_at_utc FROM play_event WHERE id = {first}"), Is.EqualTo(played));

        (string, bool) Row() => rig.Library.Read(c => c.Query("SELECT outcome, excluded FROM exposure", r => (r.GetString(0), r.GetBoolean(1)))).Single();
    }

    [Test]
    public async Task ARowThatPlaysBeforeItCountsAsShownFindsItsListenByTheEditionAndTheRow()
    {
        await using var rig = await TasteRig.CreateAsync();
        var (track, other) = (await rig.TrackAsync("Песня", "А"), await rig.TrackAsync("Другая", "Б"));
        var list = await rig.PlaylistAsync("Открытия недели", [track, other, track], "generated", RecommendationSurfaces.WeeklyDiscoveries);
        var surfaceId = list.ToString(System.Globalization.CultureInfo.InvariantCulture);
        var edition = (await rig.Exposures.EditionAsync(list, [track, other, track]))!.Value;
        Assert.That(edition.Rows, Is.EqualTo(new[] { 0, 1, 2 }));
        Assert.That(await rig.Exposures.EditionAsync(await rig.PlaylistAsync("Своё", [track]), [track]), Is.Null);

        // The last row is touched at once. The list is made anew while its track plays.
        var listen = await rig.Events.InsertOpenAsync(new NewPlayEvent(track, rig.Recording(track), "s", 1000, 0, 200_000, 0, "playlist", surfaceId, "user", EventRoute.Speaker, null, null,
            ListId: edition.ListId, ListRow: edition.Rows[2]));
        await rig.Exposures.ShownAsync(list, [track]);
        await rig.Events.CloseAsync(listen, 11_000, 10_000, 10_000, PlayEndReason.SkipNext);
        Assert.That(rig.Library.Read(c => c.Query("SELECT position, outcome FROM exposure ORDER BY position", r => (r.GetInt32(0), r.GetStringOrNull(1)))),
            Is.EqualTo(new (int, string?)[] { (0, null), (2, "early_skip") }));
        Assert.That(rig.Factor(listen), Is.EqualTo(0.6).Within(1e-9), "a skip in the discoveries, though the queue says «playlist»");

        // A listen that ended before its row was shown is found too, and one of the old edition does not go to the new one.
        await rig.Library.Writer.ExecuteAsync(c => c.Execute("UPDATE playlist SET modified_at = modified_at + 1 WHERE id = @id", ("@id", list)));
        var old = await rig.Events.InsertOpenAsync(new NewPlayEvent(other, rig.Recording(other), "s2", 2000, 0, 200_000, 0, "playlist", surfaceId, "auto", EventRoute.Speaker, null, null,
            ListId: edition.ListId, ListRow: 1));
        await rig.Events.CloseAsync(old, 202_000, 200_000, 200_000, PlayEndReason.Completed);
        var fresh = await rig.ListenAsync(track, surface: "playlist", surfaceId: surfaceId);
        await rig.Exposures.ShownAsync(list, [track, other]);

        Assert.That(rig.Library.Read(c => c.Query(
            "SELECT x.position, x.outcome, x.list_id = @old, e.id FROM exposure x LEFT JOIN play_event e ON e.exposure_id = x.id WHERE e.id IN (@listen, @stale, @fresh) ORDER BY x.id",
            r => (r.GetInt32(0), r.GetString(1), r.GetBoolean(2), r.GetInt64(3)), ("@old", edition.ListId), ("@listen", listen), ("@stale", old), ("@fresh", fresh))),
            Is.EqualTo(new[] { (2, "early_skip", true, listen), (0, "finished", false, fresh) }));
    }

    [Test]
    public async Task AListenThatIsNotCountedDoesNotMakeAnArtistKnownToTheMeasures()
    {
        await using var rig = await TasteRig.CreateAsync();
        var first = await rig.TrackAsync("Первая", "Новые");
        var second = await rig.TrackAsync("Вторая", "Новые");
        await rig.ListenAsync(first, ago: TimeSpan.FromHours(3), excluded: true);
        var id = (await rig.Exposures.QueuedAsync("r", RecommendationSurfaces.MyRadio, 0, [new("library", 1, null, null, second)])).Single();
        rig.Library.Time.Advance(TimeSpan.FromMinutes(5));
        await rig.ListenAsync(second, exposure: id, automatic: true, surface: RecommendationSurfaces.MyRadio);
        await rig.LikeAsync(second);
        rig.Library.Time.Advance(TimeSpan.FromDays(1));

        await rig.Metrics.RunAsync();

        Assert.That((await rig.Metrics.LoadAsync()).Single().NewArtists, Is.EqualTo(1));
    }

    // Shows so many tracks of «Моё радио» at a local time.
    private static async Task ShowAsync(TasteRig rig, long track, string local, int count)
    {
        MoveTo(rig, local);
        await rig.Exposures.QueuedAsync(local, RecommendationSurfaces.MyRadio, 0, Enumerable.Repeat(new ExposureEntry("library", 1, null, null, track), count).ToArray());
    }

    private static void MoveTo(TasteRig rig, string local)
    {
        var (time, zone) = (DateTime.Parse(local, System.Globalization.CultureInfo.InvariantCulture), rig.Library.Time.LocalTimeZone);
        rig.Library.Time.Advance(new DateTimeOffset(time, zone.GetUtcOffset(time)) - rig.Now);
    }

    private static async Task<PocketMusic.Core.Recommendations.Stats.SurfaceMetrics> RadioAsync(TasteRig rig, RecommendationPeriod period) =>
        (await new StatisticsReader(rig.Library.Writer, rig.Library.Time).RecommendationsAsync(period, default)).Surfaces.Single(s => s.Surface == RecommendationSurface.MyRadio);

    private static async Task<long> ShownAsync(TasteRig rig, RecommendationPeriod period) => (await RadioAsync(rig, period)).Impressions;

    [Test]
    public async Task ARunBeforeAWeekIsOverNeitherLosesDaysNorCountsThemTwice()
    {
        await using var rig = await TasteRig.CreateAsync();
        var track = await rig.TrackAsync("Песня", "Группа");
        await ShowAsync(rig, track, "2026-03-03T12:00", 100);
        await ShowAsync(rig, track, "2026-03-08T12:00", 30);
        MoveTo(rig, "2026-03-09T05:00");
        await rig.Metrics.RunAsync();
        Assert.That((await ShownAsync(rig, RecommendationPeriod.Week), await ShownAsync(rig, RecommendationPeriod.FourWeeks)), Is.EqualTo((130, 130)));

        // Six days later the next run measures from 8 March on; a week an older version saved shares days with both.
        await rig.Library.Writer.ExecuteAsync(c => c.Execute("INSERT INTO rec_metric VALUES (@end, 'my_radio', 7000, 0, 0, 0, 0, 0, 0)",
            ("@end", new DateTimeOffset(2026, 3, 7, 0, 0, 0, TimeSpan.Zero).ToUnixTimeMilliseconds())));
        MoveTo(rig, "2026-03-15T05:00");
        await rig.Metrics.RunAsync();

        Assert.That((await ShownAsync(rig, RecommendationPeriod.Week), await ShownAsync(rig, RecommendationPeriod.FourWeeks)), Is.EqualTo((30, 130)));
    }

    [Test]
    public async Task AWeekOlderThanTheFourShownOnesStaysAsItWasSaved()
    {
        await using var rig = await TasteRig.CreateAsync();
        var track = await rig.TrackAsync("Песня", "Группа");
        await ShowAsync(rig, track, "2026-03-05T12:00", 10);
        MoveTo(rig, "2026-04-01T05:00");
        await rig.Metrics.RunAsync();
        var saved = (await rig.Metrics.LoadAsync()).Single();
        Assert.That(await ShownAsync(rig, RecommendationPeriod.FourWeeks), Is.EqualTo(10));

        // The four weeks of this run begin on 10 March, a day before that week ended.
        MoveTo(rig, "2026-04-07T05:00");
        await rig.Metrics.RunAsync();

        Assert.That(await rig.Metrics.LoadAsync(), Is.EqualTo(new[] { saved }));
        Assert.That(await ShownAsync(rig, RecommendationPeriod.FourWeeks), Is.Zero, "it was shown before them");
    }

    [Test]
    public async Task AnArtistHeardInTheWeekAfterTheRecommendationStaysNewWhereverTheWeeksEnd()
    {
        await using var rig = await TasteRig.CreateAsync();
        var track = await rig.TrackAsync("Песня", "Новые");
        MoveTo(rig, "2026-03-07T23:50");
        var id = (await rig.Exposures.QueuedAsync("r", RecommendationSurfaces.MyRadio, 0, [new("library", 1, null, null, track)])).Single();
        MoveTo(rig, "2026-03-08T00:30");
        await rig.ListenAsync(track, exposure: id, automatic: true, surface: RecommendationSurfaces.MyRadio);
        await rig.LikeAsync(track);
        MoveTo(rig, "2026-03-10T05:00");
        await rig.Metrics.RunAsync();
        Assert.That((await RadioAsync(rig, RecommendationPeriod.FourWeeks)).NewArtists, Is.EqualTo(1));

        // Now midnight between the recommendation and the listen is the end of a week.
        MoveTo(rig, "2026-03-15T05:00");
        await rig.Metrics.RunAsync();

        var radio = await RadioAsync(rig, RecommendationPeriod.FourWeeks);
        Assert.That((radio.Impressions, radio.NewArtists), Is.EqualTo((1, 1)));
    }

    [Test]
    public async Task TwoWeeksOfAnOlderVersionThatShareTheHourOfTheClockAreNotAddedUp()
    {
        await using var rig = await TasteRig.CreateAsync();
        var zone = TimeZoneInfo.FindSystemTimeZoneById("Europe/Berlin");
        rig.Library.Time.SetLocalTimeZone(zone);
        var track = await rig.TrackAsync("Песня", "Группа");
        await ShowAsync(rig, track, "2026-03-22T23:30", 10);
        await rig.Library.Writer.ExecuteAsync(c =>
        {
            // Both measured 168 hours; between the two midnights there are 167.
            foreach (var end in new[] { new DateTime(2026, 3, 23), new DateTime(2026, 3, 30) })
            {
                var at = new DateTimeOffset(end, zone.GetUtcOffset(end)).ToUnixTimeMilliseconds();
                c.Execute("INSERT INTO rec_metric VALUES (@end, 'my_radio', 10, 0, 0, 0, 0, 0, 0); INSERT INTO rec_baseline VALUES (@end, 0, 0, 0, 0)", ("@end", at));
            }
        });
        MoveTo(rig, "2026-03-30T04:00");
        Assert.That(await ShownAsync(rig, RecommendationPeriod.FourWeeks), Is.EqualTo(10));

        await rig.Metrics.RunAsync();
        Assert.That((await ShownAsync(rig, RecommendationPeriod.Week), await ShownAsync(rig, RecommendationPeriod.FourWeeks)), Is.EqualTo((0, 10)), "measured again from midnight to midnight");
    }

    [Test]
    public async Task TheHourTheClockIsMovedByBelongsToOneWeek()
    {
        await using var rig = await TasteRig.CreateAsync();
        rig.Library.Time.SetLocalTimeZone(TimeZoneInfo.FindSystemTimeZoneById("Europe/Berlin"));
        var track = await rig.TrackAsync("Песня", "Группа");
        await ShowAsync(rig, track, "2026-03-22T23:30", 10);
        MoveTo(rig, "2026-03-23T12:00");
        await rig.Metrics.RunAsync();

        // The clock went forward on 29 March: this week has 167 hours.
        MoveTo(rig, "2026-03-30T12:00");
        await rig.Metrics.RunAsync();
        Assert.That((await ShownAsync(rig, RecommendationPeriod.Week), await ShownAsync(rig, RecommendationPeriod.FourWeeks)), Is.EqualTo((0, 10)));
    }

    [Test]
    public async Task OnTheDayTheClockIsMovedTheWeekEndsAtMidnight()
    {
        await using var rig = await TasteRig.CreateAsync();
        rig.Library.Time.SetLocalTimeZone(TimeZoneInfo.FindSystemTimeZoneById("Europe/Berlin"));
        await ShowAsync(rig, await rig.TrackAsync("Песня", "Группа"), "2026-03-28T23:30", 5);
        MoveTo(rig, "2026-03-29T12:00");
        await rig.Metrics.RunAsync();

        Assert.That(await ShownAsync(rig, RecommendationPeriod.Week), Is.EqualTo(5));
    }

    [Test]
    public async Task APublishedDownloadIsCreditedToTheRecommendationItCameFrom()
    {
        await using var h = await DownloadHarness.CreateAsync();
        using var session = new ExcludedSession(h.Library.Time);
        var log = new ExposureLog(h.Library.Writer, h.Library.Time, session);
        var ids = await log.QueuedAsync("d", RecommendationSurfaces.WeeklyDiscoveries, 0,
        [
            new("youtube", 1, null, null, ExternalItemId: 1, Popularity: new("YouTubeMusic", 5000)),
            new("youtube", 1, null, null, ExternalItemId: 2),
            new("youtube", 1, null, null, ExternalItemId: 3, Popularity: new("YouTubeMusic", 9000)),
        ]);
        var percentile = Percentile(0);
        h.Library.Time.Advance(TimeSpan.FromDays(10));

        DownloadRequest Request(string id, string title, long exposure, long? count) => new(DownloadKind.Track,
            new DownloadItem("YouTubeMusic", id, "https://music.youtube.com/watch?v=" + id, title, "Кино")) { Recommendation = new(exposure, count) };
        var (job, _) = await h.Store.EnqueueAsync(Request("v1", "Кукушка", ids[0], 7_000_000));
        Assert.That(await h.Store.EnqueueAsync(Request("v1", "Кукушка", ids[2], 1)), Is.EqualTo((job, false)), "the same download from another list");
        var second = Request("v2", "Группа крови", ids[1], 100);
        var (album, _) = await h.Store.EnqueueAsync(new DownloadRequest(DownloadKind.Album,
            new DownloadItem("YouTubeMusic", "album", "https://music.youtube.com/playlist?list=album", "Группа крови", "Кино"), [second with { Item = second.Item with { Index = 1 } }]));
        await h.Coordinator.CancelAsync((await h.ChildrenAsync(album)).Single().Id);
        await h.Coordinator.RetryAsync(album);
        await h.RunAsync();
        await h.RunAsync();

        var rows = h.Library.Read(c => c.Query(
            "SELECT x.track_id IS NOT NULL AND x.recording_id = (SELECT recording_id FROM track WHERE id = x.track_id), x.saved_at IS NOT NULL, x.external_item_id FROM exposure x ORDER BY x.position",
            r => (r.GetBoolean(0), r.GetBoolean(1), r.GetInt64(2))));
        Assert.That(rows, Is.EqualTo(new[] { (true, true, 1L), (true, true, 2L), (false, false, 3L) }));
        Assert.That(Percentile(0), Is.EqualTo(percentile), "the place among the others stays the one of the moment it was shown");
        Assert.That(Percentile(1), Is.Not.Null, "the count came with the download");
        Assert.That(h.Library.Read(c => c.Query("SELECT kind, surface, count(*) FROM taste_signal GROUP BY kind, surface", r => (r.GetString(0), r.GetString(1), r.GetInt64(2)))),
            Is.EqualTo(new[] { ("download", RecommendationSurfaces.WeeklyDiscoveries, 2L) }));

        // The same end of a download again gives nothing more, and a ♥ that is taken back leaves the save.
        var track = h.Library.Count("SELECT track_id FROM exposure WHERE position = 0");
        await h.Library.Writer.ExecuteAsync(c =>
        {
            foreach (var id in c.Query("SELECT id FROM download_job", r => r.GetInt64(0)))
            {
                ExposureLog.Downloaded(c, id, track, 1);
            }
        });
        Assert.That(h.Library.Count("SELECT count(*) FROM taste_signal"), Is.EqualTo(2));

        double? Percentile(int position) => h.Library.Read(c => c.Scalar<double?>("SELECT popularity_pct FROM exposure WHERE position = @p", ("@p", position)));
    }
}
