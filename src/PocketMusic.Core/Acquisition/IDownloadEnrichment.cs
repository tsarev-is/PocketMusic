namespace PocketMusic.Core.Acquisition;

/// <summary>
/// Queues optional metadata enrichment after a verified download reaches the collection.
/// Implementations should deduplicate by track ID when a publication is recovered.
/// </summary>
public interface IDownloadEnrichment
{
    /// <summary>
    /// Schedules enrichment of the published library track.
    /// </summary>
    Task AfterPublicationAsync(long trackId, CancellationToken cancellationToken);
}
