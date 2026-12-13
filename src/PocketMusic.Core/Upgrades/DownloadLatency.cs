using Microsoft.Data.Sqlite;
using PocketMusic.Core.Acquisition;
using PocketMusic.Core.Library.Data;

namespace PocketMusic.Core.Upgrades;

/// <summary>
/// The time from the owner's press to the first playable copy of a download: what the pilot
/// compares before and during its requests.
/// </summary>
public static class DownloadLatency
{
    // A download that stood waiting tells about the network or the owner, not about the queue.
    private static readonly string[] Waits =
    [
        DownloadJobStore.StateName(DownloadState.Paused), DownloadJobStore.StateName(DownloadState.WaitingForUser),
        DownloadJobStore.StateName(DownloadState.WaitingForNetwork),
    ];

    /// <summary>
    /// Remembers the first published track of a download, in the transaction that publishes it. The tracks after it add nothing.
    /// </summary>
    /// <param name="c">
    /// The connection of the transaction.
    /// </param>
    /// <param name="job">
    /// The published track.
    /// </param>
    /// <param name="now">
    /// Unix milliseconds.
    /// </param>
    internal static void Record(SqliteConnection c, DownloadJob job, long now)
    {
        // A replacement never brings the first playable copy: the track already plays. A download of a subscription or of the
        // nightly recheck has no press to count from.
        if (job.IsReplacement || job.Discography?.Subscription == true || job.FromRecheck)
            return;

        var root = c.Query(
            """
            WITH RECURSIVE up(id, parent_id, created_at) AS (
                SELECT id, parent_id, created_at FROM download_job WHERE id = @id
                UNION ALL SELECT d.id, d.parent_id, d.created_at FROM download_job d JOIN up ON d.id = up.parent_id)
            SELECT id, created_at FROM up WHERE parent_id IS NULL LIMIT 1
            """, r => (Id: r.GetInt64(0), Created: r.GetInt64(1)), ("@id", job.Id)).SingleOrDefault();
        if (root.Id == 0)
            return;

        var waited = job.StageTimes is { } stages && Waits.Any(state => stages.Contains('"' + state + '"', StringComparison.Ordinal));
        c.Execute("INSERT OR IGNORE INTO download_latency (job_id, millis, finished_at) VALUES (@id, @millis, @now)",
            ("@id", root.Id), ("@millis", waited ? null : Math.Max(0, now - root.Created)), ("@now", now));
    }

    /// <summary>
    /// The measured downloads of a period.
    /// </summary>
    /// <param name="c">
    /// The connection.
    /// </param>
    /// <param name="from">
    /// The first moment, Unix milliseconds.
    /// </param>
    /// <param name="to">
    /// The moment after the last one; <see langword="null"/> for no end.
    /// </param>
    /// <returns>
    /// The times in milliseconds.
    /// </returns>
    internal static List<long> Read(SqliteConnection c, long from, long? to) => c.Query(
        "SELECT millis FROM download_latency WHERE millis IS NOT NULL AND finished_at >= @from AND (@to IS NULL OR finished_at < @to) ORDER BY millis",
        r => r.GetInt64(0), ("@from", from), ("@to", to));

    /// <summary>
    /// The 95th percentile by the nearest rank.
    /// </summary>
    /// <param name="millis">
    /// The times.
    /// </param>
    /// <returns>
    /// The time 95 % of the downloads do not exceed, or <see langword="null"/> without any.
    /// </returns>
    public static long? P95(IEnumerable<long> millis)
    {
        var sorted = millis.Order().ToList();
        return sorted.Count == 0 ? null : sorted[(int)Math.Ceiling(sorted.Count * 0.95) - 1];
    }
}
