using PocketMusic.Core.Library;

namespace PocketMusic.Core.DataSafety.Backup;

/// <summary>
/// When the nightly job takes a snapshot: it waits for the start sequence to reach an outcome and acts on that outcome.
/// </summary>
public static class BackupJobPolicy
{
    /// <summary>
    /// Waits until the start sequence has left <see cref="CollectionStatus.Starting"/>.
    /// </summary>
    /// <param name="collection">
    /// The collection status.
    /// </param>
    /// <param name="timeout">
    /// How long to wait.
    /// </param>
    /// <param name="cancellationToken">
    /// Stops the wait.
    /// </param>
    /// <returns>
    /// The status the sequence reached.
    /// </returns>
    /// <exception cref="TimeoutException">
    /// The sequence did not finish in time.
    /// </exception>
    public static async Task<CollectionStatus> WaitForOutcomeAsync(ICollectionStatus collection, TimeSpan timeout, CancellationToken cancellationToken)
    {
        var reached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void OnChanged(object? sender, EventArgs e)
        {
            if (collection.Status != CollectionStatus.Starting)
            {
                reached.TrySetResult();
            }
        }

        collection.StatusChanged += OnChanged;
        try
        {
            if (collection.Status == CollectionStatus.Starting)
            {
                await reached.Task.WaitAsync(timeout, cancellationToken).ConfigureAwait(false);
            }

            return collection.Status;
        }
        finally
        {
            collection.StatusChanged -= OnChanged;
        }
    }

    /// <summary>
    /// Whether a snapshot is attempted for the outcome of the start sequence. Without access the attempt records «no access»
    /// for both parts; a pending restore offer is left alone (a snapshot of the empty library must not hide the owner's copy),
    /// and a database that cannot be opened has nothing to save.
    /// </summary>
    /// <param name="status">
    /// The outcome.
    /// </param>
    /// <returns>
    /// <see langword="true"/> when the service should run.
    /// </returns>
    public static bool ShouldRun(CollectionStatus status)
    {
        return status is CollectionStatus.Ready or CollectionStatus.WaitingForAccess or CollectionStatus.FolderError;
    }
}
