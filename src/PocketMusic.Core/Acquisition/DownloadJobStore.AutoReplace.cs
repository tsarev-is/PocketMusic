using Microsoft.Data.Sqlite;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Metadata.Outbound;

namespace PocketMusic.Core.Acquisition;

public sealed partial class DownloadJobStore
{
    /// <summary>
    /// The operation whose permission the copies of the automatic replacement carry.
    /// </summary>
    internal const string AutoReplaceOperation = nameof(OutboundOperation.QualityReplacement);

    private const string OpenAutoReplace = "auto_replace=1 AND grant_epoch IS NOT NULL AND superseded=0 AND state NOT IN ('imported','failed','cancelled')";

    /// <summary>
    /// Marks a job as a copy of the automatic replacement, in the transaction that created it.
    /// </summary>
    /// <param name="c">
    /// The connection of the transaction.
    /// </param>
    /// <param name="job">
    /// The job.
    /// </param>
    internal static void MarkAutoReplace(SqliteConnection c, long job) =>
        c.Execute("UPDATE download_job SET auto_replace=1 WHERE id=@id", ("@id", job));

    /// <summary>
    /// The copies of the automatic replacement that have not ended, oldest first.
    /// </summary>
    /// <param name="token">
    /// Stops the read.
    /// </param>
    /// <returns>
    /// The jobs.
    /// </returns>
    internal async Task<IReadOnlyList<DownloadJob>> GetOpenAutoReplacementsAsync(CancellationToken token = default)
    {
        await _writer.Ready.WaitAsync(token).ConfigureAwait(false);
        return await _writer.Database.ReadAsync(c => c.Query($"SELECT {Columns} FROM download_job WHERE {OpenAutoReplace} ORDER BY id", Map), token)
            .ConfigureAwait(false);
    }

    /// <summary>
    /// The unfinished copies of the automatic replacement whose permission is no longer the stored one.
    /// </summary>
    /// <returns>
    /// The jobs.
    /// </returns>
    internal async Task<IReadOnlyList<long>> AutoReplacementsToWithdrawAsync()
    {
        await _writer.Ready.ConfigureAwait(false);
        return await _writer.Database.ReadAsync(c => c.Query(
            $"""
            SELECT id FROM download_job WHERE {OpenAutoReplace} AND NOT EXISTS (
                SELECT 1 FROM operation_grant g WHERE g.operation=@op AND g.enabled=1 AND g.grant_epoch=download_job.grant_epoch)
            ORDER BY id
            """, r => r.GetInt64(0), ("@op", AutoReplaceOperation))).ConfigureAwait(false);
    }
}
