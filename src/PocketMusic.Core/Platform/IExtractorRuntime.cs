using PocketMusic.Core.Extractor;
using PocketMusic.Core.Metadata.Outbound;

namespace PocketMusic.Core.Platform;

/// <summary>
/// Runs yt-dlp and controls the version used by new extraction jobs.
/// </summary>
public interface IExtractorRuntime
{
    ExtractorVersion ActiveVersion { get; }
    ExtractorStatus Status { get; }
    event EventHandler? StatusChanged;

    Task EnsureReadyAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Persists the active version's ID while it is protected from collection. A retry of a finished job calls this again.
    /// </summary>
    Task<ExtractorVersion> PinActiveVersionAsync(
        Func<ExtractorVersion, CancellationToken, Task> persist, CancellationToken cancellationToken = default);

    /// <summary>
    /// Streams process output using the pinned ID. A nonzero exit throws after both streams have been drained.
    /// </summary>
    IAsyncEnumerable<ExtractorLine> RunAsync(
        OutboundIntent? operation, OutboundProvider provider, IReadOnlyList<string> args, string stagingDir, string version, CancellationToken cancellationToken = default);

    Task<ExtractorUpdateResult> CheckForUpdateAsync(CancellationToken cancellationToken = default);
    Task<bool> RollbackAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Records a completed extraction for rollback policy. Link identity must be canonical across retries of the same item.
    /// </summary>
    Task RecordExtractionAsync(
        string version, string linkIdentity, ExtractionOutcome outcome, CancellationToken cancellationToken = default);

    void SetChannel(ExtractorChannel channel);
    void SetAutomaticUpdates(bool enabled);
}
