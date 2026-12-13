using PocketMusic.Core.Metadata.CoverArt;
using PocketMusic.Core.Metadata.Enrichment;
using PocketMusic.Core.Metadata.Outbound;

namespace PocketMusic.Core.Acquisition.Discography;

/// <summary>
/// Hands an identified download to the shared cover policy and wakes enrichment.
/// </summary>
public sealed class DiscographyCovers(EnrichmentCoordinator enrichment, CoverPolicy? policy = null, CoverArtClient? covers = null)
{
    internal string? Cached(DiscographyEdition edition) => covers?.CachedEditionCover(edition);

    internal async Task PublishedAsync(long? trackId, bool wifiOnly, bool knownEdition, bool artworkHandled = false)
    {
        if (!artworkHandled && !knownEdition && policy is not null && trackId is { } track &&
            await policy.ReleaseOfAsync(track, CancellationToken.None).ConfigureAwait(false) is { } release)
            await policy.RefreshOneAsync(release, OutboundIntent.AfterImport, CancellationToken.None, wifiOnly).ConfigureAwait(false);
        await enrichment.SchedulePendingAsync().ConfigureAwait(false);
    }
}
