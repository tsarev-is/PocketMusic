using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;
using PocketMusic.Core.Library.Data;

namespace PocketMusic.Core.Recommendations.Evaluation;

/// <summary>
/// Receives the counts of plays that a source returned with its results.
/// </summary>
public interface IPopularityObserver
{
    /// <summary>
    /// Adds counts to the scale of a source. Never waits and never throws: a search does not depend on it.
    /// </summary>
    /// <param name="source">
    /// The source.
    /// </param>
    /// <param name="counts">
    /// The counts, without names of what they belong to.
    /// </param>
    void Observe(string source, IReadOnlyCollection<long> counts);
}

/// <summary>
/// Tells how popular a count is among the counts the same source returned before. Only for the journal of recommendations: the ranking
/// does not know it, and nothing is ever asked from the network for it.
/// </summary>
public sealed class PopularityScale(LibraryDbWriter writer, ILogger<PopularityScale> logger) : IPopularityObserver
{
    /// <inheritdoc/>
    public void Observe(string source, IReadOnlyCollection<long> counts)
    {
        if (counts.Count > 0)
        {
            _ = ObserveAsync(source, counts);
        }
    }

    /// <summary>
    /// Adds one count and finds its percentile, inside the transaction of the caller.
    /// </summary>
    /// <param name="connection">
    /// The write connection.
    /// </param>
    /// <param name="source">
    /// The source.
    /// </param>
    /// <param name="count">
    /// The count.
    /// </param>
    /// <returns>
    /// From 0 (nothing is less popular) to 100.
    /// </returns>
    internal static double Place(SqliteConnection connection, string source, long count)
    {
        Add(connection, source, [count]);
        var (below, equal, total) = connection.Query(
            """
            SELECT coalesce(sum(CASE WHEN bucket < @bucket THEN samples END), 0), coalesce(sum(CASE WHEN bucket = @bucket THEN samples END), 0), sum(samples)
            FROM popularity_bucket WHERE source = @source
            """,
            r => (r.GetInt64(0), r.GetInt64(1), r.GetInt64(2)), ("@bucket", Bucket(count)), ("@source", source)).Single();
        return 100 * (below + equal / 2.0) / total;
    }

    private static int Bucket(long count) => (int)Math.Floor(4 * Math.Log2(Math.Max(0, count) + 1.0));

    private static void Add(SqliteConnection connection, string source, IEnumerable<long> counts)
    {
        foreach (var bucket in counts.GroupBy(Bucket))
        {
            connection.Execute(
                """
                INSERT INTO popularity_bucket (source, bucket, samples) VALUES (@source, @bucket, @count)
                ON CONFLICT (source, bucket) DO UPDATE SET samples = samples + excluded.samples
                """,
                ("@source", source), ("@bucket", bucket.Key), ("@count", bucket.Count()));
        }
    }

    internal async Task ObserveAsync(string source, IReadOnlyCollection<long> counts)
    {
        try
        {
            await writer.Ready.ConfigureAwait(false);
            await writer.ExecuteAsync(c => Add(c, source, counts)).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            logger.LogWarning(exception, "The counts of a source were not added to its scale.");
        }
    }
}
