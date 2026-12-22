using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Recommendations.Explanations;
using PocketMusic.Core.Recommendations.Ranking;
using PocketMusic.Core.Recommendations.Stats;
using PocketMusic.Core.Recommendations.Taste;

namespace PocketMusic.Core.Recommendations.Evaluation;

/// <summary>
/// How one surface did in a week.
/// </summary>
/// <param name="WeekEndUtc">
/// The end of the week, Unix milliseconds.
/// </param>
/// <param name="Surface">
/// A code of <see cref="RecommendationSurfaces"/>.
/// </param>
/// <param name="Shown">
/// Recommendations shown.
/// </param>
/// <param name="Played">
/// Of them, how many sounded.
/// </param>
/// <param name="EarlySkips">
/// Of them, how many were skipped before 30 seconds.
/// </param>
/// <param name="Finished">
/// Of them, how many sounded to the end.
/// </param>
/// <param name="Saved">
/// Of them, how many got a ♥, went into a playlist or were downloaded.
/// </param>
/// <param name="Disliked">
/// Of them, how many got «Меньше такого» or «Никогда».
/// </param>
/// <param name="NewArtists">
/// Artists first heard through the surface this week whom the owner likes now.
/// </param>
public sealed record SurfaceMetrics(long WeekEndUtc, string Surface, int Shown, int Played, int EarlySkips, int Finished, int Saved, int Disliked, int NewArtists)
{
    /// <summary>
    /// From this many recommendations on, the numbers mean something.
    /// </summary>
    public const int EnoughShown = 200;

    /// <summary>
    /// «Мало данных».
    /// </summary>
    public bool LowData => Shown < EnoughShown;

    /// <summary>
    /// The share of early skips among the tracks that sounded.
    /// </summary>
    public double EarlySkipShare => Played == 0 ? 0 : (double)EarlySkips / Played;

    /// <summary>
    /// The share of finished tracks among those that sounded.
    /// </summary>
    public double FinishedShare => Played == 0 ? 0 : (double)Finished / Played;

    /// <summary>
    /// Saved for each hundred shown.
    /// </summary>
    public double SavedPer100 => Shown == 0 ? 0 : 100.0 * Saved / Shown;

    /// <summary>
    /// «Меньше такого» and «Никогда» for each hundred shown.
    /// </summary>
    public double DislikedPer100 => Shown == 0 ? 0 : 100.0 * Disliked / Shown;
}

/// <summary>
/// How often the next finished track stood among the ten best of the ranking v1 and of the simple baseline.
/// </summary>
/// <param name="WeekEndUtc">
/// The end of the week, Unix milliseconds.
/// </param>
/// <param name="Enough">
/// <see langword="false"/> for «мало данных»: less than four weeks of history.
/// </param>
/// <param name="Targets">
/// The finished tracks that were guessed at.
/// </param>
/// <param name="HitsV1">
/// How many the ranking v1 guessed.
/// </param>
/// <param name="HitsBaseline">
/// How many the frequency of the artist guessed.
/// </param>
public sealed record BaselineComparison(long WeekEndUtc, bool Enough, int Targets, int HitsV1, int HitsBaseline)
{
    /// <summary>
    /// HitRate@10 of the ranking v1.
    /// </summary>
    public double HitRateV1 => Targets == 0 ? 0 : (double)HitsV1 / Targets;

    /// <summary>
    /// HitRate@10 of the baseline.
    /// </summary>
    public double HitRateBaseline => Targets == 0 ? 0 : (double)HitsBaseline / Targets;
}

/// <summary>
/// The weekly measures of the recommendations, computed and kept on the phone. They only describe: no list and no radio reads them.
/// </summary>
public sealed class RecommendationMetrics(LibraryDbWriter writer, RecommendationService recommender, TimeProvider clock, ILogger<RecommendationMetrics> logger)
{
    private const int Best = 10;
    private const int MaxTargets = 200;

    // The longest period of the statistics.
    private const int KeptWeeks = (int)RecommendationPeriod.FourWeeks;

    /// <summary>
    /// The end of the first week measured from midnight to midnight, in <c>taste_state</c>. A week saved before it has 168 hours, whatever the clock did.
    /// </summary>
    internal const string CalendarWeeksKey = "calendar_weeks_from";

    // Enough for ten that remain when everything that sounded within four hours is left out.
    private const int Kept = 300;
    private const double LikedArtist = 0.6;

    private static readonly TimeSpan BaselineWindow = TimeSpan.FromDays(28);

    // The daily work waits for the battery: an order two days old still says what the ranking thought.
    private static readonly TimeSpan GuessAge = TimeSpan.FromDays(2);

    /// <summary>
    /// Writes what the ranking v1 and the baseline would put first now, for the comparison of the week. Both choose from the same tracks:
    /// the ones the radio may play with the settings of this moment. Nothing the owner sees changes.
    /// </summary>
    /// <param name="cancellationToken">
    /// Cancels the calculation.
    /// </param>
    /// <returns>
    /// A task that completes with both orders saved.
    /// </returns>
    public async Task GuessAsync(CancellationToken cancellationToken = default)
    {
        await writer.Ready.WaitAsync(cancellationToken).ConfigureAwait(false);
        var now = clock.GetUtcNow();
        var ranked = await recommender.RankAllAsync(cancellationToken).ConfigureAwait(false);
        if (ranked.Count == 0)
        {
            return;
        }

        var frequency = (await writer.Database.ReadAsync(c => c.Query(
            $"""
            SELECT ra.artist_id, count(*) FROM play_event e JOIN recording_artist ra ON ra.recording_id = e.recording_id AND ra.role = 'primary'
            WHERE e.counted = 1 AND {TasteEvents.EligibleListen} AND e.started_at_utc >= @from AND e.started_at_utc < @to GROUP BY ra.artist_id
            """,
            r => (Artist: r.GetInt64(0), Count: r.GetInt64(1)), ("@from", (now - BaselineWindow).ToUnixTimeMilliseconds()), ("@to", now.ToUnixTimeMilliseconds())),
            cancellationToken).ConfigureAwait(false)).ToDictionary(r => r.Artist, r => r.Count);
        var v1 = Json(ranked.Select(r => r.Track));
        var baseline = Json(ranked.Select(r => r.Track).OrderByDescending(t => t.ArtistIds.Select(id => frequency.GetValueOrDefault(id)).DefaultIfEmpty().Max()).ThenBy(t => t.TrackId));
        await writer.ExecuteAsync(c =>
        {
            c.Execute("INSERT OR REPLACE INTO rec_guess VALUES (@now, @v1, @baseline)", ("@now", now.ToUnixTimeMilliseconds()), ("@v1", v1), ("@baseline", baseline));
            c.Execute("DELETE FROM rec_guess WHERE made_at < @old", ("@old", (now - BaselineWindow).ToUnixTimeMilliseconds()));
        }, cancellationToken).ConfigureAwait(false);

        static string Json(IEnumerable<TrackCandidate> order) =>
            JsonSerializer.Serialize(order.Select(t => t.RecordingId).Take(Kept).ToArray(), RecommendationJson.Default.Int64Array);
    }

    /// <summary>
    /// Computes the four weeks that ended with the last local midnight, the ones the statistics show. The system runs the job once in every seven
    /// days, not seven days after the last time, so weeks of earlier runs may overlap with these: the new ones take the place of those that began in the
    /// same four weeks. An older week stays as it was saved.
    /// </summary>
    /// <param name="cancellationToken">
    /// Cancels the calculation.
    /// </param>
    /// <returns>
    /// A task that completes with the weeks saved.
    /// </returns>
    public async Task RunAsync(CancellationToken cancellationToken = default)
    {
        await writer.Ready.WaitAsync(cancellationToken).ConfigureAwait(false);
        var today = clock.GetLocalNow().Date;
        var end = new DateTimeOffset(today, clock.LocalTimeZone.GetUtcOffset(today));
        // A week begins where the one before it ends, also when the clock was changed in between.
        var bounds = Enumerable.Range(0, KeptWeeks + 1).Select(weeks => DaysBefore(end, 7 * weeks, clock.LocalTimeZone)).ToArray();
        var (surfaces, comparison) = await writer.Database.ReadAsync(
            c => (Measure(c, [.. bounds.Select(bound => bound.ToUnixTimeMilliseconds())], cancellationToken), Compare(c, bounds[1], end)),
            cancellationToken).ConfigureAwait(false);
        await writer.ExecuteAsync(c =>
        {
            var first = bounds[^2].ToUnixTimeMilliseconds();
            c.Execute("INSERT OR IGNORE INTO taste_state VALUES (@key, @first)", ("@key", CalendarWeeksKey), ("@first", first));
            c.Execute("DELETE FROM rec_metric WHERE week_end >= @first", ("@first", first));
            foreach (var surface in surfaces)
            {
                c.Execute("INSERT INTO rec_metric VALUES (@end, @surface, @shown, @played, @skips, @finished, @saved, @disliked, @artists)",
                    ("@end", surface.WeekEndUtc), ("@surface", surface.Surface), ("@shown", surface.Shown), ("@played", surface.Played), ("@skips", surface.EarlySkips),
                    ("@finished", surface.Finished), ("@saved", surface.Saved), ("@disliked", surface.Disliked), ("@artists", surface.NewArtists));
            }

            c.Execute("INSERT OR REPLACE INTO rec_baseline VALUES (@end, @enough, @targets, @v1, @baseline)", ("@end", comparison.WeekEndUtc),
                ("@enough", comparison.Enough), ("@targets", comparison.Targets), ("@v1", comparison.HitsV1), ("@baseline", comparison.HitsBaseline));
        }, cancellationToken).ConfigureAwait(false);
        logger.LogInformation("The weekly measures were saved: {Surfaces} surfaces, {Targets} guessed tracks.", surfaces.Count(s => s.WeekEndUtc == comparison.WeekEndUtc), comparison.Targets);
    }

    /// <summary>
    /// The saved measures, the last week first.
    /// </summary>
    /// <param name="cancellationToken">
    /// Cancels the reading.
    /// </param>
    /// <returns>
    /// The surfaces of every week.
    /// </returns>
    public async Task<IReadOnlyList<SurfaceMetrics>> LoadAsync(CancellationToken cancellationToken = default)
    {
        await writer.Ready.WaitAsync(cancellationToken).ConfigureAwait(false);
        return await writer.Database.ReadAsync(c => c.Query(
            "SELECT week_end, surface, shown, played, early_skips, finished, saved, disliked, new_artists FROM rec_metric ORDER BY week_end DESC, surface",
            r => new SurfaceMetrics(r.GetInt64(0), r.GetString(1), r.GetInt32(2), r.GetInt32(3), r.GetInt32(4), r.GetInt32(5), r.GetInt32(6), r.GetInt32(7), r.GetInt32(8))),
            cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// The saved comparisons with the baseline, the last week first.
    /// </summary>
    /// <param name="cancellationToken">
    /// Cancels the reading.
    /// </param>
    /// <returns>
    /// One comparison for a week.
    /// </returns>
    public async Task<IReadOnlyList<BaselineComparison>> LoadComparisonsAsync(CancellationToken cancellationToken = default)
    {
        await writer.Ready.WaitAsync(cancellationToken).ConfigureAwait(false);
        return await writer.Database.ReadAsync(c => c.Query(
            "SELECT week_end, enough, targets, hits_v1, hits_baseline FROM rec_baseline ORDER BY week_end DESC",
            r => new BaselineComparison(r.GetInt64(0), r.GetBoolean(1), r.GetInt32(2), r.GetInt32(3), r.GetInt32(4))), cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// The same time of the day a number of days earlier: 23 or 25 hours a day when the clock was changed.
    /// </summary>
    /// <param name="at">
    /// The moment to count from.
    /// </param>
    /// <param name="days">
    /// The number of days.
    /// </param>
    /// <param name="zone">
    /// The zone of the owner.
    /// </param>
    /// <returns>
    /// The earlier moment.
    /// </returns>
    internal static DateTimeOffset DaysBefore(DateTimeOffset at, int days, TimeZoneInfo zone)
    {
        var local = TimeZoneInfo.ConvertTime(at, zone).DateTime.AddDays(-days);
        return new DateTimeOffset(local, zone.GetUtcOffset(local));
    }

    // The weeks between the bounds, the last one first.
    private static List<SurfaceMetrics> Measure(SqliteConnection connection, long[] bounds, CancellationToken cancellationToken)
    {
        var artists = NewArtists(connection, bounds, cancellationToken);
        var result = new List<SurfaceMetrics>();
        for (var week = 0; week < artists.Length; week++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var (from, to, heard) = (bounds[week + 1], bounds[week], artists[week]);
            result.AddRange(connection.Query(
                """
                SELECT surface, count(*), count(played_at), coalesce(sum(outcome = 'early_skip'), 0), coalesce(sum(outcome IN ('finished', 'repeat')), 0), count(saved_at),
                    sum(less_like_at IS NOT NULL OR never_at IS NOT NULL)
                FROM exposure x WHERE excluded = 0 AND shown_at >= @from AND shown_at < @to
                    AND NOT EXISTS (SELECT 1 FROM playlist p WHERE p.exclude_from_recs = 1 AND x.list_id LIKE 'playlist:' || p.id || ':%')
                GROUP BY surface ORDER BY surface
                """,
                r => new SurfaceMetrics(to, r.GetString(0), r.GetInt32(1), r.GetInt32(2), r.GetInt32(3), r.GetInt32(4), r.GetInt32(5), r.GetInt32(6),
                    heard.Remove(r.GetString(0), out var count) ? count : 0), ("@from", from), ("@to", to)));

            // Recommended before the week began and first heard in it.
            result.AddRange(heard.Select(h => new SurfaceMetrics(to, h.Key, 0, 0, 0, 0, 0, 0, h.Value)));
        }

        return result;
    }

    // For each week between the bounds, how many artists every surface made known.
    private static Dictionary<string, int>[] NewArtists(SqliteConnection connection, long[] bounds, CancellationToken cancellationToken)
    {
        // A listen that is not counted does not make an artist known: the next one that is counted is the first.
        var first = connection.Query(
            $"""
            SELECT artist_id, surface, started_at_utc FROM (
                SELECT ra.artist_id, x.surface, e.started_at_utc, row_number() OVER (PARTITION BY ra.artist_id ORDER BY e.started_at_utc, e.id) number
                FROM play_event e JOIN recording_artist ra ON ra.recording_id = e.recording_id AND ra.role = 'primary'
                JOIN artist a ON a.id = ra.artist_id AND a.kind = 'normal' LEFT JOIN exposure x ON x.id = e.exposure_id AND x.excluded = 0
                WHERE (e.counted = 1 OR e.surface_type = 'import') AND {TasteEvents.EligibleListen})
            WHERE number = 1 AND surface IS NOT NULL AND started_at_utc >= @from AND started_at_utc < @to
            """,
            r => (Artist: r.GetInt64(0), Surface: r.GetString(1), At: r.GetInt64(2)), ("@from", bounds[^1]), ("@to", bounds[0]));
        var result = Enumerable.Range(1, bounds.Length - 1).Select(_ => new Dictionary<string, int>(StringComparer.Ordinal)).ToArray();
        if (first.Count == 0)
        {
            return result;
        }

        cancellationToken.ThrowIfCancellationRequested();
        var reset = AffinityStore.ResetAt(connection);
        var (signals, links) = (TasteEvents.Read(connection, reset), AffinityStore.ReadLinks(connection));
        var (artists, styles) = (AffinityStore.ReadArtistSignals(connection, reset), AffinityStore.ReadStyleSignals(connection, reset));
        for (var week = 0; week < result.Length; week++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var (from, to) = (bounds[week + 1], bounds[week]);
            var heard = first.Where(f => f.At >= from && f.At < to).ToArray();
            if (heard.Length == 0)
            {
                continue;
            }

            // The taste as it was when the week ended.
            var profile = new TasteProfile(to, TasteProfile.Sum(signals, to), links,
                signals.Where(s => s.AtUtc <= to && s.AtUtc >= to - (long)TasteTuning.ShortWindow.TotalMilliseconds), artists, styles);
            foreach (var (surface, count) in heard.Where(f => profile.Artist(f.Artist).Value > LikedArtist).CountBy(f => f.Surface, StringComparer.Ordinal))
            {
                result[week][surface] = count;
            }
        }

        return result;
    }

    // Every finished listen is compared with the newest order that was written before it. What was written then stays: the library, the
    // settings, «Никогда» and the graph of today say nothing about what the ranking would have chosen.
    private static BaselineComparison Compare(SqliteConnection connection, DateTimeOffset start, DateTimeOffset end)
    {
        var (from, to) = (start.ToUnixTimeMilliseconds(), end.ToUnixTimeMilliseconds());
        var first = connection.Scalar<long?>("SELECT min(started_at_utc) FROM play_event WHERE surface_type <> 'import'");
        if (first is null || first > (end - BaselineWindow).ToUnixTimeMilliseconds())
        {
            return new BaselineComparison(to, false, 0, 0, 0);
        }

        var guesses = connection.Query("SELECT made_at, v1, baseline FROM rec_guess WHERE made_at >= @from AND made_at < @to ORDER BY made_at DESC",
            r => (At: r.GetInt64(0), V1: Read(r.GetString(1)), Baseline: Read(r.GetString(2))), ("@from", from - (long)GuessAge.TotalMilliseconds), ("@to", to));
        var cooldown = (long)TasteTuning.Cooldown.TotalMilliseconds;
        var starts = connection.Query("SELECT recording_id, started_at_utc FROM play_event WHERE started_at_utc >= @from AND started_at_utc < @to",
            r => (Recording: r.GetInt64(0), At: r.GetInt64(1)), ("@from", from - cooldown), ("@to", to)).ToLookup(r => r.Recording, r => r.At);
        int targets = 0, v1 = 0, baseline = 0;
        foreach (var target in connection.Query(
            $"""
            SELECT e.recording_id, e.started_at_utc FROM play_event e WHERE e.outcome IN ('finished', 'repeat') AND {TasteEvents.CountedListen}
                AND e.started_at_utc >= @from AND e.started_at_utc < @to ORDER BY e.started_at_utc DESC, e.id LIMIT {MaxTargets}
            """,
            r => (Recording: r.GetInt64(0), At: r.GetInt64(1)), ("@from", from), ("@to", to)))
        {
            var guess = guesses.FirstOrDefault(g => g.At <= target.At);
            if (guess.V1 is null || target.At - guess.At > (long)GuessAge.TotalMilliseconds)
            {
                continue;
            }

            bool Hits(long[] order) => order.Where(recording => !starts[recording].Any(at => at < target.At && target.At - at < cooldown))
                .Take(Best).Contains(target.Recording);
            targets++;
            v1 += Hits(guess.V1) ? 1 : 0;
            baseline += Hits(guess.Baseline) ? 1 : 0;
        }

        return new BaselineComparison(to, targets > 0, targets, v1, baseline);

        static long[] Read(string json) => JsonSerializer.Deserialize(json, RecommendationJson.Default.Int64Array) ?? [];
    }
}
