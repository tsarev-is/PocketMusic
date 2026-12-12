using Microsoft.Data.Sqlite;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Playback.Journal;
using PocketMusic.Core.Recommendations;
using PocketMusic.Core.Recommendations.Signals;

namespace PocketMusic.Tests.Recommendations;

/// <summary>
/// The outcome of a listen and the listens that say nothing about the taste.
/// </summary>
public sealed class ListenOutcomeTests
{
    [TestCase(0.95, PlayEndReason.Completed, "finished")]
    [TestCase(0.9, PlayEndReason.SkipNext, "finished")]
    [TestCase(0.75, PlayEndReason.SkipNext, "late_skip")]
    [TestCase(0.06, PlayEndReason.SkipNext, "early_skip")]
    [TestCase(0.06, PlayEndReason.SkipPrev, "early_skip")]
    [TestCase(0.06, PlayEndReason.Stop, "partial")]
    [TestCase(0.4, PlayEndReason.SkipNext, "partial")]
    public async Task AClosedListenHasOneOutcomeByTheShareThatSounded(double share, PlayEndReason reason, string outcome)
    {
        await using var rig = await TasteRig.CreateAsync();
        var track = await rig.TrackAsync("Песня", "Группа");

        Assert.That(rig.Outcome(await rig.ListenAsync(track, share, reason)), Is.EqualTo(outcome));
    }

    [Test]
    public async Task ASeekToTheEndDoesNotFinishATrack()
    {
        await using var rig = await TasteRig.CreateAsync();
        var track = await rig.TrackAsync("Песня", "Группа", durationMs: 240_000);
        var id = await rig.Events.InsertOpenAsync(new NewPlayEvent(track, 0, "s", 1, 0, 240_000, 0, "tracks", null, "user", EventRoute.Speaker, null, null));

        // 0:00 to 0:10, then 3:40 to 4:00 of 4:00.
        await rig.Events.CloseAsync(id, 31_000, 30_000, 240_000, PlayEndReason.Completed);

        Assert.That(rig.Outcome(id), Is.EqualTo("partial"));
    }

    [Test]
    public async Task AFinishedTrackRaisesTheTrackAndItsArtist()
    {
        await using var rig = await TasteRig.CreateAsync();
        var track = await rig.TrackAsync("Песня", "Группа");
        var (before, artist) = (await rig.OfAsync(track), await rig.OfArtistAsync("Группа"));

        await rig.ListenAsync(track, 0.95);

        Assert.That(await rig.OfAsync(track), Is.GreaterThan(before));
        Assert.That(await rig.OfArtistAsync("Группа"), Is.GreaterThan(artist));
    }

    [Test]
    public async Task ASecondFinishInTheSessionIsARepeat()
    {
        await using var rig = await TasteRig.CreateAsync();
        var track = await rig.TrackAsync("Песня", "Группа");

        var first = await rig.ListenAsync(track, session: "one");
        var again = await rig.ListenAsync(track, session: "one");
        var later = await rig.ListenAsync(track, session: "two");

        Assert.That(new[] { rig.Outcome(first), rig.Outcome(again), rig.Outcome(later) }, Is.EqualTo(new[] { "finished", "repeat", "finished" }));
    }

    [Test]
    public async Task AnEarlySkipOfARadioTrackCostsMoreThanOfAChosenOne()
    {
        await using var rig = await TasteRig.CreateAsync();
        var radio = await rig.TrackAsync("Радио", "Первая");
        var chosen = await rig.TrackAsync("Своя", "Вторая");
        var before = await rig.OfAsync(radio);

        await rig.SkipAsync(radio);
        await rig.SkipAsync(chosen, automatic: false, surface: "tracks");

        Assert.That(await rig.OfAsync(radio), Is.LessThan(await rig.OfAsync(chosen)));
        Assert.That(await rig.OfAsync(chosen), Is.LessThan(before));
    }

    [TestCase(SignalIgnoreReason.FocusLoss)]
    [TestCase(SignalIgnoreReason.OutputDisconnected)]
    [TestCase(SignalIgnoreReason.LongPause)]
    [TestCase(SignalIgnoreReason.ProcessKilled)]
    [TestCase(SignalIgnoreReason.RouteChangeSkip)]
    public async Task AnInterruptedListenStaysInTheHistoryAndChangesNothing(SignalIgnoreReason reason)
    {
        await using var rig = await TasteRig.CreateAsync();
        var track = await rig.TrackAsync("Песня", "Группа");
        var before = await rig.OfAsync(track);

        await rig.ListenAsync(track, 0.05, PlayEndReason.SkipNext, automatic: true, ignore: reason);

        Assert.That(await rig.OfAsync(track), Is.EqualTo(before));
        Assert.That(rig.Library.Count("SELECT count(*) FROM play_event"), Is.EqualTo(1));
    }

    [Test]
    public async Task LeafingThroughCountsThirtyPercentForEverySkip()
    {
        await using var rig = await TasteRig.CreateAsync();
        var skips = new List<long>();
        for (var i = 0; i < 5; i++)
        {
            skips.Add(await rig.SkipAsync(await rig.TrackAsync("Песня " + i, "Группа " + i), 2, session: "one"));
        }

        var alone = await rig.SkipAsync(await rig.TrackAsync("Одна", "Другая"), 2, session: "two");

        Assert.That(skips.Select(rig.Factor), Is.All.EqualTo(0.3).Within(1e-9), "the first skip belongs to the series too");
        Assert.That(rig.Factor(alone), Is.EqualTo(1));
    }

    [Test]
    public async Task AnEarlySkipInTheDiscoveriesCountsSixtyPercent()
    {
        await using var rig = await TasteRig.CreateAsync();
        var skip = await rig.SkipAsync(await rig.TrackAsync("Песня", "Группа"), 10, surface: RecommendationSurfaces.WeeklyDiscoveries);

        Assert.That(rig.Factor(skip), Is.EqualTo(0.6).Within(1e-9));
    }

    [Test]
    public async Task ListensOfEarlierVersionsAreClassifiedAtTheFirstCalculation()
    {
        await using var rig = await TasteRig.CreateAsync();
        var track = await rig.TrackAsync("Песня", "Группа");
        var listen = await rig.ListenAsync(track);
        var expected = await rig.OfAsync(track);
        await rig.Library.Writer.ExecuteAsync(c => c.Execute(
            "UPDATE play_event SET outcome = NULL; DELETE FROM affinity_cache; DELETE FROM affinity_dirty; INSERT INTO affinity_dirty SELECT recording_id FROM play_event"));

        Assert.That(await rig.OfAsync(track), Is.EqualTo(expected).Within(1e-9));
        Assert.That(rig.Outcome(listen), Is.EqualTo("finished"));
    }

    [Test]
    public async Task TheMigrationKeepsTheDataOfTheLastReleaseAndMarksItForTheFirstCalculation()
    {
        var path = Path.Combine(Path.GetTempPath(), "pocketmusic-rec-" + Guid.NewGuid().ToString("N") + ".db");
        try
        {
            using var connection = new SqliteConnection($"Data Source={path};Pooling=False");
            connection.Open();
            await new MigrationRunner(MigrationRunner.LoadEmbedded().Where(m => m.Version <= 36)).ApplyAsync(connection, CancellationToken.None);
            connection.Execute(
                """
                INSERT INTO artist (id, name, name_norm, sort_name) VALUES (1, 'Группа', 'группа', 'Группа');
                INSERT INTO recording (id, title, duration_ms) VALUES (1, 'Песня', 200000), (2, 'Другая', 200000), (3, 'Третья', 200000), (4, 'Нет', 200000);
                INSERT INTO track (id, recording_id, title_norm, added_at) VALUES (1, 1, 'песня', 1), (2, 2, 'другая', 1), (3, 3, 'третья', 1), (4, 4, 'нет', 1);
                INSERT INTO playlist (id, name, created_at) VALUES (1, 'Дорога', 1);
                INSERT INTO playlist_item (playlist_id, pos, track_id, added_at) VALUES (1, 0, 3, 1);
                INSERT INTO feedback (target_type, target_id, kind, created_at_utc, surface) VALUES ('recording', 2, 'like', 1, 'test'), ('artist', 1, 'never', 1, 'test');
                INSERT INTO play_event (track_id, recording_id, session_id, started_at_utc, tz_offset_min, ended_at_utc, duration_ms, played_ms, max_pos_ms, end_reason,
                    surface_type, initiated_by, route, last_checkpoint_at_utc, counted)
                VALUES (1, 1, 's', 1, 180, 200001, 200000, 200000, 200000, 'completed', 'tracks', 'user', 'speaker', 200001, 1);
                INSERT INTO queue_entry (entry_id, seq, track_id, part, source_index) VALUES (1, 1, 1, 'source', 0);
                """);

            await new MigrationRunner().ApplyAsync(connection, CancellationToken.None);

            Assert.Multiple(() =>
            {
                Assert.That(MigrationRunner.GetVersion(connection), Is.EqualTo(new MigrationRunner().LatestVersion));
                Assert.That(connection.Query("SELECT recording_id FROM affinity_dirty ORDER BY 1", r => r.GetInt64(0)), Is.EqualTo(new long[] { 1, 2, 3 }));
                Assert.That(connection.Scalar<long>("SELECT count(*) FROM play_event WHERE outcome IS NULL AND excluded = 0 AND signal_factor = 1"), Is.EqualTo(1));
                Assert.That(connection.Scalar<long>("SELECT count(*) FROM playlist WHERE exclude_from_recs = 0"), Is.EqualTo(1));
                Assert.That(connection.Scalar<long>("SELECT count(*) FROM feedback"), Is.EqualTo(2));
                Assert.That(connection.Scalar<long>("SELECT count(*) FROM queue_entry WHERE origin_exposure_id IS NULL"), Is.EqualTo(1));
                foreach (var table in new[] { "exposure", "artist_edge", "affinity_cache", "taste_signal", "style", "graph_artist", "popularity_bucket", "rec_metric", "rec_baseline" })
                {
                    Assert.That(connection.Scalar<long>($"SELECT count(*) FROM {table}"), Is.Zero, table);
                }
            });
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Test]
    public void StoredOutcomesHaveNames() => Assert.That(
        new[] { "finished", "late_skip", "early_skip", "repeat", "partial", null }.Select(ListenOutcomeCodes.Parse),
        Is.EqualTo(new ListenOutcome?[] { ListenOutcome.Finished, ListenOutcome.LateSkip, ListenOutcome.EarlySkip, ListenOutcome.Repeat, ListenOutcome.Partial, null }));
}
