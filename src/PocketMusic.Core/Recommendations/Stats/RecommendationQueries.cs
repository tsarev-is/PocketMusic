using Microsoft.Data.Sqlite;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Recommendations.Evaluation;

namespace PocketMusic.Core.Recommendations.Stats;

/// <summary>
/// The M4 producer filters excluded plays, imports, previews and opted-out playlists before
/// writing its weekly counters. Apply the same exclusions to raw popularity observations.
/// </summary>
internal static class RecommendationQueries
{
    private static readonly Dictionary<string, RecommendationSurface> Surfaces = new()
    {
        ["my_radio"] = RecommendationSurface.MyRadio,
        ["radio"] = RecommendationSurface.SeedRadio,
        ["mix"] = RecommendationSurface.Mixes,
        ["on_repeat"] = RecommendationSurface.OnRepeat,
        ["favorites_mix"] = RecommendationSurface.FavoritesMix,
        ["forgotten_favorites"] = RecommendationSurface.ForgottenFavorites,
        ["weekly_mood"] = RecommendationSurface.WeeklyMood,
        ["right_now"] = RecommendationSurface.RightNow,
        ["discoveries"] = RecommendationSurface.DiscoverWeekly,
        ["release_radar"] = RecommendationSurface.ReleaseRadar,
        ["autoplay"] = RecommendationSurface.Autoplay,
        ["smart_shuffle"] = RecommendationSurface.SmartShuffle,
    };

    internal static RecommendationReport Read(SqliteConnection db, TimeProvider clock, RecommendationPeriod period)
    {
        // The journal and the weekly job are added by the recommendations. M3 has neither.
        var sources = db.Query("""
            SELECT name FROM sqlite_master WHERE type = 'table' AND name IN ('rec_metric', 'rec_baseline', 'exposure')
            """, r => r.GetString(0));

        var now = clock.GetUtcNow().ToUnixTimeMilliseconds();
        const long week = 7L * TimeSpan.MillisecondsPerDay;
        // The comparison is written by every run of the job, also after a week in which nothing was shown. The system may wait nearly two weeks
        // between two runs.
        var end = sources.Contains("rec_baseline")
            ? db.Scalar<long?>("SELECT max(week_end) FROM rec_baseline WHERE week_end <= @now AND week_end > @from",
                ("@now", now), ("@from", now - 2 * week)) ?? now
            : now;
        var start = RecommendationMetrics.DaysBefore(DateTimeOffset.FromUnixTimeMilliseconds(end), 7 * (int)period, clock.LocalTimeZone).ToUnixTimeMilliseconds();
        var metrics = new Dictionary<string, SurfaceMetrics>();
        if (sources.Contains("rec_metric"))
        {
            var (weeks, parameters) = Sql.InList(WeeksOf(db, start, end));
            var rows = db.Query($"""
                SELECT surface, sum(shown), sum(played), sum(early_skips), sum(finished), sum(saved),
                    sum(disliked), sum(new_artists)
                FROM rec_metric WHERE week_end IN {weeks} GROUP BY surface
                """, r => (Key: r.GetString(0), Shown: r.GetInt64(1), Played: r.GetInt64(2), Skips: r.GetInt64(3),
                    Finished: r.GetInt64(4), Saved: r.GetInt64(5), Disliked: r.GetInt64(6), Artists: r.GetInt64(7)), parameters);
            foreach (var row in rows)
                if (Surfaces.TryGetValue(row.Key, out var surface))
                    metrics.Add(row.Key, new(surface, row.Shown, row.Played, row.Skips, row.Finished, row.Saved, row.Disliked, row.Artists));
        }

        var comparison = sources.Contains("rec_baseline") ? db.Query("""
            SELECT week_end, enough, targets, hits_v1, hits_baseline FROM rec_baseline
            WHERE week_end <= @now ORDER BY week_end DESC LIMIT 1
            """, r => !r.GetBoolean(1) || r.GetInt64(2) == 0 ? null : new WeeklyComparison(
                DateTimeOffset.FromUnixTimeMilliseconds(r.GetInt64(0)),
                (decimal)r.GetInt64(3) / r.GetInt64(2), (decimal)r.GetInt64(4) / r.GetInt64(2)), ("@now", now)).SingleOrDefault() : null;

        var popularity = sources.Contains("exposure") ? ReadPopularity(db, start, end) : null;
        return new(Surfaces.Select(s => metrics.GetValueOrDefault(s.Key) ?? new SurfaceMetrics(s.Value)).ToArray(),
            comparison, popularity);
    }

    // Weeks of runs that were no seven days apart share days: from the end back, only weeks that do not are added up. A week of an older version has
    // 168 hours. One that was measured from midnight to midnight may have an hour less, and midnight moves with the zone, but never by half a day.
    private static long[] WeeksOf(SqliteConnection db, long start, long end)
    {
        var weeks = new List<long>();
        var calendar = db.Scalar<long?>("SELECT value FROM taste_state WHERE key = @key", ("@key", RecommendationMetrics.CalendarWeeksKey)) ?? long.MaxValue;
        var next = end;
        foreach (var week in db.Query("SELECT DISTINCT week_end FROM rec_metric WHERE week_end >= @first AND week_end <= @end ORDER BY week_end DESC",
            r => r.GetInt64(0), ("@first", start + (long)(6.5 * TimeSpan.MillisecondsPerDay)), ("@end", end)))
        {
            if (week == end || next - week >= (next >= calendar ? 6.5 : 7) * TimeSpan.MillisecondsPerDay)
            {
                weeks.Add(next = week);
            }
        }

        return [.. weeks];
    }

    private static Popularity? ReadPopularity(SqliteConnection db, long start, long end)
    {
        var (list, parameters) = Sql.InList(Surfaces.Keys.ToArray());
        var groups = db.Query($"""
            SELECT CASE WHEN popularity_pct BETWEEN 0 AND 100
                THEN min(4, cast(popularity_pct / 20 AS INTEGER)) ELSE 5 END bucket,
                count(*), count(saved_at)
            FROM exposure e WHERE surface IN {list} AND shown_at >= @start AND shown_at < @end
                AND external_item_id IS NOT NULL AND e.excluded = 0
                AND NOT EXISTS (
                    SELECT 1 FROM play_event p WHERE p.exposure_id = e.id AND (
                        p.excluded = 1 OR p.history_import_id IS NOT NULL OR p.surface_type IN ('import', 'preview')
                        OR (p.surface_type = 'playlist' AND EXISTS (
                            SELECT 1 FROM playlist l WHERE l.id = p.surface_id AND l.exclude_from_recs = 1))))
            GROUP BY bucket
            """, r => (Bucket: r.GetInt32(0), Shown: r.GetInt64(1), Saved: r.GetInt64(2)),
            [.. parameters, ("@start", start), ("@end", end)]);
        if (groups.Count == 0) return null;

        var shown = new long[6];
        var saved = new long[6];
        foreach (var group in groups)
        {
            shown[group.Bucket] = group.Shown;
            saved[group.Bucket] = group.Saved;
        }
        return new(shown, saved);
    }
}
