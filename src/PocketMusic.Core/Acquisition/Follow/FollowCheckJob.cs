using PocketMusic.Core.DataSafety.Backup;
using PocketMusic.Core.Library;

namespace PocketMusic.Core.Acquisition.Follow;

/// <summary>
/// A run of the daily job of the check: the job may start the process, so it waits for the start sequence and the reconciliation of
/// the library before it checks, and tells the new releases once.
/// </summary>
public static class FollowCheckJob
{
    /// <summary>
    /// How long the job waits for the start sequence to reach an outcome.
    /// </summary>
    public static readonly TimeSpan StartTimeout = TimeSpan.FromMinutes(2);

    /// <summary>
    /// Runs the check when the library is ready and shows one notification of the releases not told yet.
    /// </summary>
    /// <param name="collection">
    /// The outcome of the start sequence.
    /// </param>
    /// <param name="reconciled">
    /// Completes when the reconciliation of the library after the start is over.
    /// </param>
    /// <param name="check">
    /// The check.
    /// </param>
    /// <param name="follows">
    /// Remembers what the notification told.
    /// </param>
    /// <param name="notify">
    /// Shows the notification.
    /// </param>
    /// <param name="token">
    /// Stops the run; the artists not checked wait for the next one.
    /// </param>
    /// <param name="startTimeout">
    /// How long the start sequence may take; <see cref="StartTimeout"/> by default.
    /// </param>
    /// <returns>
    /// Whether the job asks to run again before its next period: the library was still starting, or the check was deferred.
    /// </returns>
    public static async Task<bool> RunAsync(ICollectionStatus collection, Func<CancellationToken, Task> reconciled, FollowCheck check,
        ArtistFollows follows, Action<IReadOnlyList<FollowedRelease>> notify, CancellationToken token, TimeSpan? startTimeout = null)
    {
        CollectionStatus status;
        try
        {
            status = await BackupJobPolicy.WaitForOutcomeAsync(collection, startTimeout ?? StartTimeout, token).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            return true;
        }

        if (status == CollectionStatus.Starting)
            return true;
        if (status != CollectionStatus.Ready)
            return false;
        await reconciled(token).ConfigureAwait(false);
        var result = await check.RunAsync(token).ConfigureAwait(false);
        if (result.Found.Count > 0)
        {
            notify(result.Found);
            await follows.MarkNotifiedAsync(result.Found).ConfigureAwait(false);
        }

        return result.Outcome == FollowCheckOutcome.Deferred;
    }
}
