using PocketMusic.Core.Metadata.Enrichment;

namespace PocketMusic.Core.Acquisition.Discography;

/// <summary>
/// Wakes the enrichment queue after publishing an identified edition track.
/// </summary>
public sealed class DiscographyCovers(EnrichmentCoordinator enrichment)
{
    internal Task PublishedAsync() => enrichment.SchedulePendingAsync();
}
