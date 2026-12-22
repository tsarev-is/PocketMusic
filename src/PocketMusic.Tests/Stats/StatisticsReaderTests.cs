using Microsoft.Data.Sqlite;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Playback;
using PocketMusic.Core.Playback.Journal;
using PocketMusic.Core.Recommendations.Stats;
using PocketMusic.Tests.Library;
using PocketMusic.Tests.LibraryUi;

namespace PocketMusic.Tests.Stats;

public sealed class StatisticsReaderTests
{
    private TempLibrary _library = null!;
    private StatisticsReader _reader = null!;

    [SetUp]
    public async Task SetUp()
    {
        _library = await TempLibrary.CreateAsync();
        await UiCollection.Seed(_library, 12, 12);
        _reader = new(_library.Writer, _library.Time);
    }

    [TearDown]
    public async Task TearDown() => await _library.DisposeAsync();

    private static void Play(SqliteConnection db, int track = 1, long played = 180000, long duration = 240000,
        string surface = "tracks", int daysAgo = 0, int offset = 0, int minutes = 0)
    {
        var time = TempLibrary.Start.AddDays(-daysAgo).AddMinutes(minutes).ToUnixTimeMilliseconds();
        db.Execute("""
            INSERT INTO play_event(track_id,recording_id,session_id,started_at_utc,tz_offset_min,ended_at_utc,
                duration_ms,played_ms,surface_type,initiated_by,route,last_checkpoint_at_utc,counted)
            VALUES(@id,@id,'session',@time,@offset,@time+@played,@duration,@played,@surface,'user','speaker',@time,@counted)
            """, ("@id", track), ("@time", time), ("@offset", offset), ("@duration", duration), ("@played", played),
            ("@surface", surface), ("@counted", JournalCodes.IsCountedPlay(played, duration)));
    }

    [Test]
    public async Task TimeIncludesSkipsAndExcludedSessionsButCountsUseStrictJournalThresholds()
    {
        await _library.Writer.ExecuteAsync(db =>
        {
            EnsureExclusions(db);
            Play(db, played: 40000);
            Play(db, played: 120000);
            Play(db, played: 240000, duration: 1200000);
            Play(db, played: 270000, duration: 1200000);
            Play(db, 2, 120001);
            Play(db, 2, 3600000, 3600000);
            db.Execute("UPDATE play_event SET excluded = 1 WHERE played_ms = 3600000");
        });
        var result = await _reader.ListeningAsync(ListeningPeriod.Month, default);
        Assert.That((result.PlayedMs, result.Plays, result.Artists), Is.EqualTo((4390001L, 3L, 2L)));
        Assert.That(result.TopTracks.Select(t => (t.Id, t.Plays)), Is.EqualTo(new[] { (2L, 2L), (1L, 1L) }));
    }

    [Test]
    public async Task ImportedOrPreviewOnlyIsEmptyEvenForAllTimeAndAnOldPlayMakesOnlyTheWeekEmpty()
    {
        await _library.Writer.ExecuteAsync(db =>
        {
            Play(db, surface: "import");
            Play(db, surface: "preview");
            Play(db, played: 0);
            Play(db, 2);
            db.Execute("UPDATE play_event SET history_import_id=1 WHERE track_id=2");
        });
        var empty = await _reader.ListeningAsync(ListeningPeriod.All, default);
        Assert.That(empty.HasHistory, Is.False);
        Assert.That(empty.PlayedMs, Is.Zero);
        await _library.Writer.ExecuteAsync(db => Play(db, daysAgo: 7));
        var week = await _reader.ListeningAsync(ListeningPeriod.Week, default);
        Assert.That(week.HasHistory, Is.True);
        Assert.That(week.PlayedMs, Is.Zero);
        Assert.That((await _reader.ListeningAsync(ListeningPeriod.All, default)).Plays, Is.EqualTo(1));
    }

    [TestCase(ListeningPeriod.Week)]
    [TestCase(ListeningPeriod.Month)]
    [TestCase(ListeningPeriod.Year)]
    public async Task LocalDayOfTheTripDeterminesTheCutoffAndMidnightInvalidatesTheCache(ListeningPeriod period)
    {
        await _library.Writer.ExecuteAsync(db =>
        {
            // At 00:30 UTC it was still 23:30 on the preceding local day.
            Play(db, daysAgo: (int)period - 1, minutes: -690, offset: -60);
            Play(db, 2, daysAgo: (int)period, minutes: 690, offset: 30);
            Play(db, 3, daysAgo: (int)period - 1);
            Play(db, 4);
        });
        var report = await _reader.ListeningAsync(period, default);
        Assert.That(report.TopTracks.Select(t => t.Id), Is.EqualTo(new[] { 2, 3, 4 }));
        Assert.That(await _reader.ListeningAsync(period, default), Is.SameAs(report));
        _library.Time.Advance(TimeSpan.FromDays(1));
        Assert.That((await _reader.ListeningAsync(period, default)).Plays, Is.EqualTo(1));
    }

    [Test]
    public async Task PlaybackCheckpointsReuseTheReportUntilTheJournalEventCloses()
    {
        var writer = _library.Writer;
        await writer.ExecuteAsync(db => Play(db));
        var journal = new PlayEventRepository(writer);
        var now = TempLibrary.Start.ToUnixTimeMilliseconds();
        var id = await journal.InsertOpenAsync(new(2, 2, "playing", now, 0, 60_000, 0, "tracks", null,
            "user", EventRoute.Speaker, null, null));
        var report = await _reader.ListeningAsync(ListeningPeriod.All, default);
        var snapshots = new PlaybackSnapshotStore(writer, _library.Time, _library.Log.For<PlaybackSnapshotStore>());
        var resume = new ResumePointRepository(writer);
        for (var elapsed = 5000; elapsed <= 15000; elapsed += 5000)
        {
            await journal.CheckpointAsync(id, elapsed, elapsed, now + elapsed);
            await snapshots.SaveAsync(new PlaybackSnapshot(PlaybackQueue.Empty, elapsed), writeQueue: false);
            await resume.UpsertAsync(new(ResumeObjectType.Queue, 0, 2, 0, elapsed, false, null, now + elapsed));
            Assert.That(await _reader.ListeningAsync(ListeningPeriod.All, default), Is.SameAs(report));
        }

        await journal.CloseAsync(id, now + 60_000, 60_000, 60_000, PlayEndReason.Completed);
        var updated = await _reader.ListeningAsync(ListeningPeriod.All, default);
        Assert.That(updated.PlayedMs, Is.EqualTo(report.PlayedMs + 60_000));
        Assert.That(updated.Plays, Is.EqualTo(report.Plays + 1));
    }

    [Test]
    public async Task EqualPlayCountsUseTheLibraryOrderForCyrillicCaseAndEquivalentNames()
    {
        await _library.Writer.ExecuteAsync(db =>
        {
            db.Execute("""
                UPDATE artist SET name='ёж', name_norm='еж', sort_name='0еж' WHERE id=1;
                UPDATE artist SET name='Zoo', name_norm='zoo', sort_name='1zoo' WHERE id=2;
                """);
            string[] names = ["Zoo", "ёж", "Еж", "alpha"];
            for (var i = 0; i < names.Length; i++)
            {
                db.Execute("""
                    UPDATE track SET title_override=@name, title_norm=@norm WHERE id=@id;
                    UPDATE release SET title=@name, title_norm=@norm WHERE id=@id;
                    """, ("@id", i + 1), ("@name", names[i]), ("@norm", Core.Text.NameNormalizer.Normalize(names[i])));
                Play(db, i + 1);
            }
        });

        var report = await _reader.ListeningAsync(ListeningPeriod.All, default);
        Assert.That(report.TopArtists.Select(t => t.Id), Is.EqualTo(new[] { 1, 2 }));
        Assert.That(report.TopAlbums.Select(t => t.Id), Is.EqualTo(new[] { 2, 3, 4, 1 }));
        Assert.That(report.TopTracks.Select(t => t.Id), Is.EqualTo(new[] { 2, 3, 4, 1 }));
    }

    [Test]
    public async Task TopTenTiesUseNameThenIdAndHiddenPlaysStayOnlyInTotals()
    {
        await _library.Writer.ExecuteAsync(db =>
        {
            for (var i = 1; i <= 12; i++) Play(db, i);
            Play(db, 1);
            db.Execute("""
                UPDATE track SET title_override = 'A', title_norm = 'a' WHERE id IN (11,12);
                INSERT INTO recording_artist(recording_id,artist_id,role,position) VALUES(2,1,'feat',1),(2,2,'feat',2);
                """);
        });
        var report = await _reader.ListeningAsync(ListeningPeriod.All, default);
        Assert.That(report.TopTracks.Select(t => t.Id), Is.EqualTo(new[] { 1,11,12,2,3,4,5,6,7,8 }));
        Assert.That(report.TopAlbums.Count, Is.EqualTo(10));
        Assert.That(report.TopArtists.Select(a => a.Plays), Is.EqualTo(new[] { 8, 6 }));
        await _library.Writer.ExecuteAsync(db => db.Execute("UPDATE track SET hidden_at=1 WHERE id=1; UPDATE release SET hidden_at=1 WHERE id=2"));
        var visible = await _reader.ListeningAsync(ListeningPeriod.All, default);
        Assert.That(visible.TopTracks.Select(t => t.Id), Is.EqualTo(new[] { 11,12,3,4,5,6,7,8,9,10 }));
        Assert.That(visible.TopAlbums.All(a => a.Id > 2), Is.True);
        Assert.That(visible.TopArtists.Select(a => a.Plays), Is.EqualTo(new[] { 5, 5 }));
        Assert.That((visible.PlayedMs, visible.Plays), Is.EqualTo((13 * 180000L, 13L)));
    }

    [Test]
    public async Task UnknownAndVariousArtistsAreNoArtistsOfTheReport()
    {
        await _library.Writer.ExecuteAsync(db =>
        {
            for (var track = 1; track <= 3; track++) Play(db, track);
            db.Execute("""
                INSERT INTO artist(id,name,name_norm,sort_name,kind) VALUES(901,'Неизвестный исполнитель','неизвестный','неизвестный','unknown'),
                    (902,'Разные исполнители','разные','разные','various'),(903,'Группа','группа','группа','normal');
                DELETE FROM recording_artist WHERE recording_id IN (1,2,3);
                INSERT INTO recording_artist(recording_id,artist_id,position) VALUES(1,901,0),(2,902,0),(3,903,0);
                """);
        });

        var report = await _reader.ListeningAsync(ListeningPeriod.Month, default);

        Assert.That((report.Artists, report.Plays, report.TopTracks.Count), Is.EqualTo((1L, 3L, 3)), "their plays count");
        Assert.That(report.TopArtists.Select(a => a.Name), Is.EqualTo(new[] { "Группа" }));
    }

    [Test]
    public async Task LargeJournalUsesAnIndependentReaderEvenWhileTheWriterIsBusy()
    {
        await _library.Writer.ExecuteAsync(db => db.Execute("""
            WITH RECURSIVE n(i) AS (SELECT 1 UNION ALL SELECT i+1 FROM n WHERE i<100000)
            INSERT INTO play_event(track_id,recording_id,session_id,started_at_utc,tz_offset_min,played_ms,
                surface_type,initiated_by,route,last_checkpoint_at_utc,counted)
            SELECT 1,1,'s',i,0,180000,'tracks','user','speaker',i,1 FROM n
            """));
        using var release = new ManualResetEventSlim();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var write = _library.Writer.ExecuteAsync(_ => { entered.SetResult(); release.Wait(TimeSpan.FromSeconds(15)); });
        try
        {
            await entered.Task;
            var result = await _reader.ListeningAsync(ListeningPeriod.All, default).WaitAsync(TimeSpan.FromSeconds(10));
            Assert.That((result.PlayedMs, result.TopTracks.Single().Plays), Is.EqualTo((18000000000L, 100000L)));
        }
        finally
        {
            release.Set();
            await write;
        }
    }

    [Test]
    public async Task BeforeM4AllTenSurfacesHaveNoImpressionsAndThereIsNoComparisonOrPopularity()
    {
        var result = await _reader.RecommendationsAsync(RecommendationPeriod.Week, default);
        Assert.That(result.Surfaces.Select(s => s.Surface), Is.EqualTo(Enum.GetValues<RecommendationSurface>()));
        Assert.That(result.Surfaces.All(s => s.Impressions == 0 && !s.LowSample), Is.True);
        Assert.That(result.Comparison, Is.Null);
        Assert.That(result.Popularity, Is.Null);
    }

    private static void EnsureExclusions(SqliteConnection db)
    {
        if (db.Scalar<int>("SELECT count(*) FROM pragma_table_info('play_event') WHERE name='excluded'") == 0)
            db.Execute("ALTER TABLE play_event ADD COLUMN excluded INTEGER DEFAULT 0");
        if (db.Scalar<int>("SELECT count(*) FROM pragma_table_info('playlist') WHERE name='exclude_from_recs'") == 0)
            db.Execute("ALTER TABLE playlist ADD COLUMN exclude_from_recs INTEGER DEFAULT 0");
    }

    // The subset of the recommendations-v1 schema used by the reader, before the producer is installed.
    private Task SeedRecommendations() => _library.Writer.ExecuteAsync(db =>
    {
        EnsureExclusions(db);
        db.Execute("""
            INSERT INTO playlist(id,name,exclude_from_recs) VALUES(99,'P',1);
            CREATE TABLE IF NOT EXISTS rec_metric(week_end,surface,shown,played,early_skips,finished,saved,disliked,new_artists);
            CREATE TABLE IF NOT EXISTS rec_baseline(week_end,enough,targets,hits_v1,hits_baseline);
            CREATE TABLE IF NOT EXISTS exposure(id INTEGER PRIMARY KEY,list_id,surface,position,external_item_id,
                candidate_source,score,popularity_pct,excluded,shown_at,saved_at);
            CREATE INDEX IF NOT EXISTS ix_exposure_shown ON exposure(surface,shown_at);
            INSERT INTO rec_metric VALUES
                (@end,'my_radio',30,20,10,8,1,1,1),
                (@end,'radio',31,1,0,1,0,0,0),
                (@end,'mix',32,1,0,1,0,0,0),
                (@end,'on_repeat',33,1,0,1,0,0,0),
                (@end,'favorites_mix',34,1,0,1,0,0,0),
                (@end,'forgotten_favorites',35,1,0,1,0,0,0),
                (@end,'discoveries',36,1,0,1,0,0,0),
                (@end,'release_radar',37,1,0,1,0,0,0),
                (@end,'autoplay',38,1,0,1,0,0,0),
                (@end,'smart_shuffle',39,1,0,1,0,0,0),
                (@end,'weekly_mood',40,1,0,1,0,0,0),
                (@end,'right_now',41,1,0,1,0,0,0),
                (@end-21*86400000,'my_radio',170,130,5,82,7,1,2),
                (@end-28*86400000,'my_radio',999,1,1,0,0,0,0),
                (@end+7*86400000,'my_radio',999,1,1,0,0,0,0);
            INSERT INTO rec_baseline VALUES (@end-604800000,1,100,12,9),(@end,1,100,23,15);
            INSERT INTO exposure(list_id,surface,position,external_item_id,candidate_source,score,popularity_pct,excluded,shown_at,saved_at)
                VALUES ('x','my_radio',0,NULL,'local',1,NULL,0,@end-1,NULL),
                       ('x','my_radio',1,21,'external',1,15,1,@end-1,@end);
            """, ("@end", TempLibrary.Start.AddDays(-1).ToUnixTimeMilliseconds()));

        foreach (var surface in new[] { "playlist", "import", "preview", "my_radio" })
        {
            Play(db, surface: surface);
            var exposure = db.Insert("""
                INSERT INTO exposure(list_id,surface,position,external_item_id,candidate_source,score,popularity_pct,excluded,shown_at,saved_at)
                VALUES (@list,'my_radio',0,42,'external',1,15,0,@at,@at)
                """, ("@list", surface), ("@at", TempLibrary.Start.AddDays(-2).ToUnixTimeMilliseconds()));
            db.Execute("UPDATE play_event SET exposure_id=@id, surface_id='99', excluded=surface_type='my_radio' WHERE surface_type=@surface",
                ("@id", exposure), ("@surface", surface));
        }
    });

    [Test]
    public async Task EveryWeeklySurfaceKeyMapsToItsOwnRow()
    {
        await SeedRecommendations();
        var report = await _reader.RecommendationsAsync(RecommendationPeriod.Week, default);
        Assert.That(report.Surfaces.Select(s => s.Surface), Is.EqualTo(Enum.GetValues<RecommendationSurface>()));
        Assert.That(report.Surfaces.Select(s => s.Impressions), Is.EqualTo(new long[] { 30, 31, 32, 33, 34, 35, 40, 41, 36, 37, 38, 39 }));
    }

    [Test]
    public async Task WeeklyCountersUsePlayedAndShownDenominatorsAndIgnoreIneligibleExternalImpressions()
    {
        await SeedRecommendations();
        var week = await _reader.RecommendationsAsync(RecommendationPeriod.Week, default);
        var four = await _reader.RecommendationsAsync(RecommendationPeriod.FourWeeks, default);
        Assert.That(week.Surfaces[0].LowSample, Is.True);
        Assert.That(week.Surfaces[0].Impressions, Is.EqualTo(30));
        var radio = four.Surfaces[0];
        Assert.That(radio, Is.EqualTo(new SurfaceMetrics(RecommendationSurface.MyRadio, 200, 150, 15, 90, 8, 2, 3)));
        Assert.That(radio.EarlySkipPercent, Is.EqualTo(10m));
        Assert.That(radio.CompletionPercent, Is.EqualTo(60m));
        Assert.That(radio.PerHundred(radio.Saves), Is.EqualTo(4m));
        Assert.That(radio.LowSample, Is.False);
        Assert.That(four.Popularity, Is.Null);
        Assert.That((four.Comparison!.RankingRate, four.Comparison.BaselineRate), Is.EqualTo((0.23m, 0.15m)));
        await _library.Writer.ExecuteAsync(db => db.Execute("INSERT INTO rec_baseline VALUES (@now,0,0,0,0)",
            ("@now", TempLibrary.Start.ToUnixTimeMilliseconds())));
        Assert.That((await _reader.RecommendationsAsync(RecommendationPeriod.Week, default)).Comparison, Is.Null);
    }

    [Test]
    public async Task OfSavedWeeksThatShareDaysOnlyOneIsCounted()
    {
        await SeedRecommendations();
        var end = TempLibrary.Start.AddDays(-1);
        await _library.Writer.ExecuteAsync(db =>
        {
            // Older versions measured seven days at every run, whenever the run before was.
            foreach (var (at, shown) in new[] { (end.AddDays(-2), 5000), (end.AddDays(-7), 100), (end.AddDays(-9), 7000) })
                db.Execute("INSERT INTO rec_metric VALUES (@at,'my_radio',@shown,0,0,0,0,0,0)", ("@at", at.ToUnixTimeMilliseconds()), ("@shown", shown));
        });

        Assert.That((await _reader.RecommendationsAsync(RecommendationPeriod.Week, default)).Surfaces[0].Impressions, Is.EqualTo(30));
        Assert.That((await _reader.RecommendationsAsync(RecommendationPeriod.FourWeeks, default)).Surfaces[0].Impressions, Is.EqualTo(300), "30, 100 and the 170 of the fourth week");
    }

    [Test]
    public async Task ExternalCandidatesAndSavesHaveSeparateQuintilesIncludingUnknownAndOneHundred()
    {
        await SeedRecommendations();
        await _library.Writer.ExecuteAsync(db => db.Execute("""
            WITH RECURSIVE n(i) AS (SELECT 0 UNION ALL SELECT i+1 FROM n WHERE i<59)
            INSERT INTO exposure(list_id,surface,position,external_item_id,candidate_source,score,popularity_pct,excluded,shown_at,saved_at)
            SELECT 'mix','mix',i,i+1,'external',1,CASE WHEN i=59 THEN 100 WHEN i>=50 THEN NULL ELSE (i%5)*20 END,
                0,@time,CASE WHEN i<8 OR i=50 THEN @time END FROM n
            """, ("@time", TempLibrary.Start.AddDays(-15).ToUnixTimeMilliseconds())));
        Assert.That((await _reader.RecommendationsAsync(RecommendationPeriod.Week, default)).Popularity, Is.Null);
        var result = (await _reader.RecommendationsAsync(RecommendationPeriod.FourWeeks, default)).Popularity!;
        Assert.That(result.Shown, Is.EqualTo(new[] { 10,10,10,10,11,9 }));
        Assert.That(result.Saved, Is.EqualTo(new[] { 2,2,2,1,1,1 }));
    }
}
