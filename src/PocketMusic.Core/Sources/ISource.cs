using PocketMusic.Core.Acquisition;
using PocketMusic.Core.Metadata.Outbound;

namespace PocketMusic.Core.Sources;

/// <summary>
/// Operations a source adapter can perform.
/// </summary>
[Flags]
public enum SourceCapabilities
{
    /// <summary>
    /// Identify a link or expand its collection.
    /// </summary>
    Resolve = 1,
    /// <summary>
    /// Transfer a recording to staging.
    /// </summary>
    Download = 2,
}

/// <summary>
/// A source resolves collection links and transfers recordings through the acquisition pipeline.
/// Single recordings can be resolved and downloaded in the same process.
/// </summary>
public interface ISource
{
    /// <summary>
    /// Operations supported by this adapter.
    /// </summary>
    SourceCapabilities Capabilities { get; }
    /// <summary>
    /// Whether the adapter serves the given outbound provider.
    /// </summary>
    bool Handles(OutboundProvider provider);
    /// <summary>
    /// Runs a resolution or transfer and reports acquisition events.
    /// </summary>
    IAsyncEnumerable<EngineEvent> RunAsync(DownloadUnit unit, string stagingRoot, string version, CancellationToken token);
}
