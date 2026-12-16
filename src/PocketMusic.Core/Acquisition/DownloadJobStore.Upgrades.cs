using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Metadata.Outbound;

namespace PocketMusic.Core.Acquisition;

public sealed partial class DownloadJobStore
{
    /// <summary>
    /// The operation whose permission the upgrades carry.
    /// </summary>
    internal const string UpgradeOperation = nameof(OutboundOperation.QualityUpgrade);

    // The upgrades and the copies of the automatic replacement share the table and the steps of the downloads, but not the queue: every list
    // of jobs the queue, its notification and the screen «Загрузки» read leaves them out.
    private const string NotUpgrade = "swap_kind IS NOT 'upgrade' AND auto_replace = 0";

    /// <summary>
    /// The upgrades that have not ended, oldest first.
    /// </summary>
    /// <param name="token">
    /// Stops the read.
    /// </param>
    /// <returns>
    /// The jobs.
    /// </returns>
    internal async Task<IReadOnlyList<DownloadJob>> GetUpgradesAsync(CancellationToken token = default)
    {
        await _writer.Ready.WaitAsync(token).ConfigureAwait(false);
        return await _writer.Database.ReadAsync(c => c.Query(
            $"""
            SELECT {Columns} FROM download_job WHERE superseded=0 AND swap_kind='upgrade' AND state NOT IN ('imported','failed','cancelled')
            ORDER BY id
            """, Map), token).ConfigureAwait(false);
    }

    /// <summary>
    /// Tells whether a download of the owner runs or is about to: an upgrade gives way to it. A download that waits for the network, for a
    /// choice or on a pause does not hold the upgrades, and neither does a repair that only waits for its turn.
    /// </summary>
    /// <param name="token">
    /// Stops the read.
    /// </param>
    /// <returns>
    /// <see langword="true"/> while such a download exists.
    /// </returns>
    internal async Task<bool> HasOwnerWorkAsync(CancellationToken token = default)
    {
        await _writer.Ready.WaitAsync(token).ConfigureAwait(false);
        return await _writer.Database.ReadAsync(c => c.Scalar<long>(
            $"""
            SELECT EXISTS(SELECT 1 FROM download_job WHERE superseded=0 AND {NotUpgrade} AND {NotAtNight} AND kind IN ('track','link')
                AND (state IN ('resolving','downloading','verifying','publishing') OR state='queued' AND swap_kind IS NOT 'repair'))
            """) != 0, token).ConfigureAwait(false);
    }

    /// <summary>
    /// Waits until no download of the owner runs or is about to: work without a press starts nothing before it.
    /// </summary>
    /// <param name="token">
    /// Gives up.
    /// </param>
    /// <returns>
    /// A task that completes when the network is free of the owner's downloads.
    /// </returns>
    internal async Task WaitForOwnerAsync(CancellationToken token)
    {
        while (true)
        {
            var changed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            void OnChanged() => changed.TrySetResult();
            Changed += OnChanged;
            try
            {
                if (!await HasOwnerWorkAsync(token).ConfigureAwait(false))
                    return;
                await changed.Task.WaitAsync(token).ConfigureAwait(false);
            }
            finally
            {
                Changed -= OnChanged;
            }
        }
    }

    /// <summary>
    /// The unfinished upgrades whose permission is no longer the stored one, or every unfinished upgrade of a track.
    /// </summary>
    /// <param name="trackId">
    /// The track, or <see langword="null"/> for the upgrades without a valid permission.
    /// </param>
    /// <returns>
    /// The jobs.
    /// </returns>
    internal async Task<IReadOnlyList<long>> UpgradesToWithdrawAsync(long? trackId)
    {
        await _writer.Ready.ConfigureAwait(false);
        return await _writer.Database.ReadAsync(c => c.Query(
            """
            SELECT id FROM download_job WHERE swap_kind='upgrade' AND state NOT IN ('imported','failed','cancelled')
                AND (target_track_id=@track OR @track IS NULL AND NOT EXISTS (
                    SELECT 1 FROM operation_grant g WHERE g.operation=@op AND g.enabled=1 AND g.grant_epoch=download_job.grant_epoch))
            ORDER BY id
            """, r => r.GetInt64(0), ("@track", trackId), ("@op", UpgradeOperation))).ConfigureAwait(false);
    }

    /// <summary>
    /// Reads the ended upgrades whose staging may still be there: its deletion failed, or the process ended before it. A copy that waits for
    /// the owner belongs to the replacement journal and is not among them.
    /// </summary>
    internal async Task<IReadOnlyList<DownloadJob>> GetUpgradeLeftoversAsync(CancellationToken token)
    {
        await _writer.Ready.WaitAsync(token).ConfigureAwait(false);
        return await _writer.Database.ReadAsync(c => c.Query(
            $"""
            SELECT {Columns} FROM download_job WHERE swap_kind='upgrade' AND (staging_path IS NOT NULL OR staged_file IS NOT NULL)
                AND (state IN ('failed','cancelled') OR state='imported' AND staged_file IS NOT NULL)
                AND NOT EXISTS (SELECT 1 FROM file_swap s WHERE s.download_job_id=download_job.id AND s.state IN ('review','pending'))
                AND NOT EXISTS (SELECT 1 FROM upgrade_pilot_track p WHERE p.job_id=download_job.id AND p.state='pending')
            ORDER BY id
            """, Map), token).ConfigureAwait(false);
    }

    /// <summary>
    /// Forgets the staging of an ended upgrade once it is deleted.
    /// </summary>
    internal Task ForgetStagingAsync(long id) => _writer.ExecuteAsync(c => c.Execute(
        "UPDATE download_job SET staging_path=NULL, staged_file=NULL WHERE id=@id AND state IN ('imported','failed','cancelled')", ("@id", id)));
}
