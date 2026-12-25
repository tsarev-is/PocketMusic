using Microsoft.Extensions.Logging;
using PocketMusic.Core.Acquisition;

namespace PocketMusic.Core.Metadata.Enrichment;

/// <summary>
/// The enrichment of imported files as automatic work: ordinary background jobs, portions of 50 files with a cursor, any network
/// (the requests are small). It runs apart from the player: playing, pausing or changing a track starts no request, and the lyrics
/// and credits steps wait while a track plays.
/// </summary>
public sealed class EnrichmentWork(EnrichmentStore store, EnrichmentEngine engine, ILogger<EnrichmentWork> logger) : IMaintenanceWork
{
    /// <summary>
    /// The name of the work and of its cursor.
    /// </summary>
    public const string WorkName = "metadata-enrichment";

    /// <inheritdoc />
    public string Name => WorkName;

    /// <inheritdoc />
    public MaintenanceConstraints Constraints { get; } = new(MaintenanceNetwork.Any);

    /// <summary>
    /// Nothing waits for an answer any more. It may be raised from any flow.
    /// </summary>
    public event Action? Drained;

    /// <inheritdoc />
    public async Task PrepareAsync(CancellationToken cancellationToken)
    {
        try
        {
            // Every run, whatever started it (an import, the system), first takes in what has become due: credits older than their
            // time, «текста нет» past its recheck period, a pause that is over.
            await engine.QueueDueAsync().ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not (OperationCanceledException or OutOfMemoryException))
        {
            logger.LogWarning(exception, "{Code} The due lyrics and credits could not be queued.", "MD-004");
        }
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<long>> NextAsync(long? after, int count, CancellationToken cancellationToken)
    {
        // The cursor is ignored: every item leaves the queue when it is processed, and what is queued while a run goes (a track
        // imported, a file queued again) has any number, so a cursor would skip it.
        var next = await store.NextPendingAsync(count, cancellationToken).ConfigureAwait(false);
        if (next.Count == 0)
        {
            Drained?.Invoke();
        }

        return next;
    }

    /// <inheritdoc />
    public async Task ProcessAsync(long item, CancellationToken cancellationToken)
    {
        try
        {
            await engine.EnrichAsync(item, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not (OperationCanceledException or OutOfMemoryException))
        {
            // One file never stops the portion: it waits for the next one.
            logger.LogWarning(exception, "{Code} The enrichment of file {File} failed.", "MD-003", item);
            await store.SetOutcomeAsync(item, EnrichmentOutcome.Unavailable).ConfigureAwait(false);
        }
    }
}
