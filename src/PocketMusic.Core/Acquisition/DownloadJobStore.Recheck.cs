using Microsoft.Data.Sqlite;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Metadata.Outbound;

namespace PocketMusic.Core.Acquisition;

public sealed partial class DownloadJobStore
{
    /// <summary>
    /// The operation whose permission the finds of the nightly recheck carry.
    /// </summary>
    internal const string RecheckOperation = nameof(OutboundOperation.WishlistRecheck);

    /// <summary>
    /// The origin of the finds of the nightly recheck (<c>download_job.origin</c>).
    /// </summary>
    internal const string RecheckOrigin = "recheck";

    // The finds of the nightly recheck are on the screen «Загрузки», but only the pass runs them until the owner takes them over.
    private const string NotAtNight = "NOT ((origin IS 'recheck' OR auto_replace = 1) AND grant_epoch IS NOT NULL)";

    private const string OpenRecheck = "origin='recheck' AND grant_epoch IS NOT NULL AND superseded=0 AND state NOT IN ('imported','failed','cancelled')";

    /// <summary>
    /// Queues a find of the nightly recheck for its wish, while the consent of the pass is the stored one, the day has room for the copy and
    /// the owner did nothing with the wish since the find. A download of the same copy the owner asked for is only joined.
    /// </summary>
    /// <param name="request">
    /// The sure copy.
    /// </param>
    /// <param name="wish">
    /// The item of «Желаемое» as the pass saved it.
    /// </param>
    /// <param name="grant">
    /// The number of the permission of the pass.
    /// </param>
    /// <param name="hasRoom">
    /// Whether the limits of the day allow the copy, asked in the transaction that creates the job.
    /// </param>
    /// <param name="take">
    /// Takes one item of the day in the same transaction.
    /// </param>
    /// <returns>
    /// The job and whether it was created now; <see langword="null"/> when nothing was queued.
    /// </returns>
    internal async Task<(long Id, bool Created)?> EnqueueRecheckAsync(DownloadRequest request, WishlistItem wish, long grant,
        Func<SqliteConnection, bool> hasRoom, Action<SqliteConnection> take)
    {
        long last = 0;
        var created = false;
        var id = await EnqueueGuardedAsync(request, c =>
        {
            last = c.Scalar<long?>("SELECT max(id) FROM download_job") ?? 0;
            return IsRecheckGranted(c, grant) && WishlistStore.IsUnchanged(c, wish) && hasRoom(c);
        }, (c, job) =>
        {
            WishlistStore.AttachDownload(c, wish.Id, job, request.Item.Discography?.Edition);
            if (job <= last)
                return;
            created = true;
            MarkRecheck(c, job, grant);
            // A copy that turned out to be in the collection takes nothing: nothing is downloaded.
            if (Load(c, job) is { IsFinished: false })
                take(c);
        }).ConfigureAwait(false);
        return id is { } found ? (found, created) : null;
    }

    /// <summary>
    /// Marks a job and its tracks as a find of the nightly recheck, in the transaction that created it.
    /// </summary>
    internal static void MarkRecheck(SqliteConnection c, long job, long grant) => c.Execute(
        $"UPDATE download_job SET origin='{RecheckOrigin}', grant_epoch=@grant WHERE id=@id OR parent_id=@id", ("@id", job), ("@grant", grant));

    /// <summary>
    /// The finds of earlier passes that have not ended, oldest first: albums and single tracks.
    /// </summary>
    /// <param name="token">
    /// Stops the read.
    /// </param>
    /// <returns>
    /// The jobs.
    /// </returns>
    internal async Task<IReadOnlyList<DownloadJob>> GetOpenRechecksAsync(CancellationToken token = default)
    {
        await _writer.Ready.WaitAsync(token).ConfigureAwait(false);
        return await _writer.Database.ReadAsync(c => c.Query(
            $"SELECT {Columns} FROM download_job WHERE parent_id IS NULL AND {OpenRecheck} ORDER BY id", Map), token).ConfigureAwait(false);
    }

    /// <summary>
    /// Reads a job with everything below it.
    /// </summary>
    internal async Task<IReadOnlyList<DownloadJob>> GetTreeAsync(long root)
    {
        await _writer.Ready.ConfigureAwait(false);
        return await _writer.Database.ReadAsync(c => Tree(c, root)).ConfigureAwait(false);
    }

    /// <summary>
    /// The unfinished finds whose permission is no longer the stored one.
    /// </summary>
    internal async Task<IReadOnlyList<DownloadJob>> RechecksToWithdrawAsync()
    {
        await _writer.Ready.ConfigureAwait(false);
        return await _writer.Database.ReadAsync(c => c.Query(
            $"""
            SELECT {Columns} FROM download_job WHERE parent_id IS NULL AND {OpenRecheck} AND NOT EXISTS (
                SELECT 1 FROM operation_grant g WHERE g.operation=@op AND g.enabled=1 AND g.grant_epoch=download_job.grant_epoch)
            ORDER BY id
            """, Map, ("@op", RecheckOperation))).ConfigureAwait(false);
    }

    /// <summary>
    /// The owner pressed a button of the download: from now on it, with everything below it, is an ordinary download of the owner. The other
    /// tracks of its album stay with the pass. The owner, the Wi-Fi rule and the way the job goes on change together: no executor finds it
    /// with one and without the others.
    /// </summary>
    /// <param name="id">
    /// The job, or a track of an album.
    /// </param>
    /// <param name="wifiOnly">
    /// The Wi-Fi rule of the press.
    /// </param>
    /// <param name="goesOn">
    /// How an unfinished job goes on now, or <see langword="null"/> when it stays as it is.
    /// </param>
    /// <returns>
    /// The jobs that belonged to the nightly recheck.
    /// </returns>
    internal async Task<IReadOnlyList<DownloadJob>> TakeOverAsync(long id, bool wifiOnly, Func<DownloadJob, DownloadTrigger?> goesOn)
    {
        await _writer.Ready.ConfigureAwait(false);
        var taken = await _writer.ExecuteAsync(c =>
        {
            var found = TakeOver(c, id);
            SetWifiOnly(c, found.Select(job => job.Id), wifiOnly);
            var parents = new HashSet<long>();
            foreach (var job in found.Where(job => job is { IsWorkItem: true, IsFinished: false }))
            {
                if (goesOn(job) is { } trigger)
                    ApplyCore(c, job.Id, trigger, DownloadReason.None, null, quiet: true, parents);
            }

            foreach (var parent in parents)
                RefreshAncestors(c, parent);
            return found;
        }).ConfigureAwait(false);
        if (taken.Count > 0)
            RaiseChanged();
        return taken;
    }

    private static IReadOnlyList<DownloadJob> TakeOver(SqliteConnection c, long id)
    {
        var taken = Tree(c, id).Where(job => job is { FromRecheck: true, RunsAtNight: true }).ToList();
        foreach (var job in taken)
            Release(c, job.Id);
        return taken;
    }

    /// <summary>
    /// Takes one job out of the nightly recheck and leaves what is below it.
    /// </summary>
    internal Task ReleaseFromRecheckAsync(long id) => _writer.ExecuteAsync(c => Release(c, id));

    private static void Release(SqliteConnection c, long id) => c.Execute("UPDATE download_job SET grant_epoch=NULL WHERE id=@id AND origin='recheck'", ("@id", id));

    /// <summary>
    /// The downloaded file of a find is not the recording the source promised: it waits in staging for the owner («Нужна проверка»), no
    /// request is made for it any more, and the copy is not offered for the wish again.
    /// </summary>
    /// <param name="id">
    /// The job.
    /// </param>
    /// <param name="code">
    /// What did not agree.
    /// </param>
    /// <returns>
    /// A task that completes when the job waits.
    /// </returns>
    internal async Task HoldMismatchAsync(long id, string? code)
    {
        var held = await _writer.ExecuteAsync(c =>
        {
            if (ApplyCore(c, id, DownloadTrigger.WaitForUser, DownloadReason.RecheckMismatch, j => j with { ErrorDetail = code, Speed = null })
                is not { Accepted: true } transition)
                return false;
            // Only this file is settled: the other tracks of an album stay with the pass.
            Release(c, id);
            c.Execute(
                """
                INSERT OR IGNORE INTO wishlist_rejection (item_id, source, source_id)
                SELECT id, @source, @sid FROM external_item WHERE active_download_id=@id AND @source IS NOT NULL AND @sid IS NOT NULL
                """, ("@id", id), ("@source", transition.Job.Source), ("@sid", transition.Job.SourceId));
            return true;
        }).ConfigureAwait(false);
        if (held)
            RaiseChanged();
    }

    private static bool IsRecheckGranted(SqliteConnection c, long grant) => c.Scalar<long>(
        "SELECT count(*) FROM operation_grant WHERE operation=@op AND enabled=1 AND grant_epoch=@epoch", ("@op", RecheckOperation), ("@epoch", grant)) != 0;
}
