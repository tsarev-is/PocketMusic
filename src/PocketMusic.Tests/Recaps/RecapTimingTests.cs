using System.Diagnostics;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Recommendations.Recaps;

namespace PocketMusic.Tests.Recaps;

/// <summary>
/// The time a year takes to count. No other fixture runs beside it: what it measures is the count, not the rest of the suite.
/// </summary>
[NonParallelizable]
public sealed class RecapTimingTests
{
    [Test]
    public async Task AHundredThousandListensAreCountedInTime()
    {
        await using var rig = await RecapRig.CreateAsync(40);
        await rig.Library.Writer.ExecuteAsync(c => c.Execute(
            """
            WITH RECURSIVE n(i) AS (SELECT 1 UNION ALL SELECT i + 1 FROM n WHERE i < 5000)
            INSERT INTO artist (id, name, name_norm, sort_name) SELECT 100 + i, 'Artist ' || i, 'artist ' || i, 'artist ' || i FROM n WHERE i <= 1000;
            WITH RECURSIVE n(i) AS (SELECT 1 UNION ALL SELECT i + 1 FROM n WHERE i < 5000) INSERT INTO recording (id, title, duration_ms) SELECT 1000 + i, 'Song ' || i, 240000 FROM n;
            INSERT INTO track (id, recording_id, release_id, title_norm, added_at) SELECT id, id, 1 + id % 40, lower(title), id FROM recording WHERE id > 1000;
            INSERT INTO recording_artist (recording_id, artist_id) SELECT id, 101 + id % 1000 FROM recording WHERE id > 1000;
            INSERT INTO track_genre SELECT id, 'Genre ' || (id % 30) FROM track WHERE id > 1000;
            WITH RECURSIVE n(i) AS (SELECT 1 UNION ALL SELECT i + 1 FROM n WHERE i < 100000)
            INSERT INTO play_event (track_id, recording_id, session_id, started_at_utc, tz_offset_min, ended_at_utc, duration_ms, played_ms, surface_type, initiated_by, route,
                last_checkpoint_at_utc, counted)
            SELECT 1001 + (i * 7919) % 5000, 1001 + (i * 7919) % 5000, 's', @start + i * 300000, 180, @start + i * 300000 + 200000, 240000, 200000, 'tracks', 'user', 'speaker', 0, 1 FROM n
            """, ("@start", new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero).ToUnixTimeMilliseconds())));

        // Other processes share the processor: the fastest of a few runs is the time of the work itself.
        var best = long.MaxValue;
        for (var run = 0; run < 10 && best > 700; run++)
        {
            var watch = Stopwatch.StartNew();
            var data = rig.Build(RecapPeriod.Year(2026));
            best = Math.Min(best, watch.ElapsedMilliseconds);
            Assert.That(data.Plays, Is.GreaterThan(99_000));
            Assert.That(data.Tracks, Has.Count.EqualTo(RecapBuilder.YearTracks));
        }

        TestContext.Out.WriteLine($"{best} ms");
        Assert.That(best, Is.LessThanOrEqualTo(700));
    }
}
