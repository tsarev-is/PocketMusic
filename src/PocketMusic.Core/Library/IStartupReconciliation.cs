namespace PocketMusic.Core.Library;

/// <summary>
/// Reconciliation of the publication journal at start; the scanner runs only after it has completed.
/// </summary>
public interface IStartupReconciliation
{
    /// <summary>
    /// Whether the reconciliation has completed in this process.
    /// </summary>
    bool IsComplete { get; }

    /// <summary>
    /// Brings unfinished publications to an end.
    /// </summary>
    /// <param name="cancellationToken">
    /// Stops the reconciliation.
    /// </param>
    /// <returns>
    /// A task that completes when the reconciliation is done.
    /// </returns>
    Task ReconcileAsync(CancellationToken cancellationToken);
}

/// <summary>
/// Default until data safety provides the publication journal: there is nothing to reconcile.
/// </summary>
public sealed class CompletedStartupReconciliation : IStartupReconciliation
{
    /// <inheritdoc />
    public bool IsComplete => true;

    /// <inheritdoc />
    public Task ReconcileAsync(CancellationToken cancellationToken)
    {
        return Task.CompletedTask;
    }
}
