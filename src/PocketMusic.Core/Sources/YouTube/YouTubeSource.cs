using System.Runtime.CompilerServices;
using Microsoft.Extensions.Logging;
using PocketMusic.Core.Acquisition;
using PocketMusic.Core.Platform;
using PocketMusic.Core.Metadata.Outbound;

namespace PocketMusic.Core.Sources.YouTube;

/// <summary>
/// Resolves YouTube collections and downloads their audio through the registered outbound operation.
/// </summary>
public sealed class YouTubeSource(IExtractorRuntime runtime, YouTubeAlbums albums, YouTubeHealth health, ILogger<YouTubeSource> logger) : ISource
{
    /// <summary>
    /// Supports resolution and transfer.
    /// </summary>
    public SourceCapabilities Capabilities => SourceCapabilities.Resolve | SourceCapabilities.Download;

    /// <summary>
    /// Accepts both YouTube providers.
    /// </summary>
    public bool Handles(OutboundProvider provider) => provider is OutboundProvider.YouTube or OutboundProvider.YouTubeMusic;

    /// <summary>
    /// Looks up album metadata when needed and runs the pinned extractor.
    /// </summary>
    public async IAsyncEnumerable<EngineEvent> RunAsync(DownloadUnit unit, string stagingRoot, string version,
        [EnumeratorCancellation] CancellationToken token)
    {
        AlbumEdition? edition = null;
        if (unit.Owner is { Kind: DownloadKind.Link, Link.Type: LinkType.Album, SourceId: { } id })
        {
            var intent = OutboundIntent.SelectedDownload(unit.WifiOnly);
            try { edition = await albums.ReadAsync(id, intent, token).ConfigureAwait(false); }
            catch (OutboundServiceDisabledException) { throw new EngineFailedException(EngineError.SourceDisabled, "service_disabled"); }
            catch (OutboundWifiRequiredException) { throw new EngineFailedException(EngineError.Transient, "wifi_required"); }
            catch (OutboundBlockedException) { throw new EngineFailedException(EngineError.Blocked, "outbound_blocked"); }
        }

        await foreach (var item in YtDlpDownloadEngine.RunExtractorAsync(runtime, logger, unit, stagingRoot, version, token, edition, health.RecordAsync)
            .ConfigureAwait(false))
            yield return item;
    }
}
