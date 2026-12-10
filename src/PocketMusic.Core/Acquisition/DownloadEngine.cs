using System.Runtime.CompilerServices;
using Microsoft.Extensions.Logging;
using PocketMusic.Core.Extractor;
using PocketMusic.Core.Metadata.Outbound;
using PocketMusic.Core.Platform;

namespace PocketMusic.Core.Acquisition;

/// <summary>
/// The process failed as a whole (its exit code), after the events of its items.
/// </summary>
/// <param name="Error">
/// The class of the error of the process.
/// </param>
/// <param name="Code">
/// The technical code.
/// </param>
public sealed class EngineFailedException(EngineError Error, string Code) : IOException("The download process failed: " + Code + ".")
{
    /// <summary>
    /// Gets the class of the error.
    /// </summary>
    public EngineError Error { get; } = Error;

    /// <summary>
    /// Gets the technical code.
    /// </summary>
    public string Code { get; } = Code;
}

/// <summary>
/// Downloads the items of a unit into staging and reports per item.
/// </summary>
public interface IDownloadEngine
{
    /// <summary>
    /// Pins the engine version for the jobs of a unit; the version is written to the jobs before the process starts.
    /// </summary>
    /// <param name="persist">
    /// Writes the version to the jobs.
    /// </param>
    /// <param name="cancellationToken">
    /// Stops the wait.
    /// </param>
    /// <returns>
    /// The pinned version.
    /// </returns>
    Task<string> PinVersionAsync(Func<string, CancellationToken, Task> persist, CancellationToken cancellationToken);

    /// <summary>
    /// Runs one process.
    /// </summary>
    /// <param name="unit">
    /// The process: an album with its missing tracks, or a track.
    /// </param>
    /// <param name="stagingRoot">
    /// The staging folder of the unit's owner.
    /// </param>
    /// <param name="version">
    /// The pinned version.
    /// </param>
    /// <param name="cancellationToken">
    /// Stops the process; partial files stay.
    /// </param>
    /// <returns>
    /// The events of the items; a failed process throws <see cref="EngineFailedException"/> after them.
    /// </returns>
    IAsyncEnumerable<EngineEvent> RunAsync(DownloadUnit unit, string stagingRoot, string version, CancellationToken cancellationToken);
}

/// <summary>
/// The engine of M2: yt-dlp in the APK, every process through the outbound boundary with the operation «Download».
/// </summary>
public sealed class YtDlpDownloadEngine(IExtractorRuntime runtime, ILogger<YtDlpDownloadEngine> logger) : IDownloadEngine
{
    /// <inheritdoc />
    public async Task<string> PinVersionAsync(Func<string, CancellationToken, Task> persist, CancellationToken cancellationToken)
    {
        var version = await runtime.PinActiveVersionAsync((v, token) => persist(v.Id, token), cancellationToken).ConfigureAwait(false);
        return version.Id;
    }

    /// <inheritdoc />
    public async IAsyncEnumerable<EngineEvent> RunAsync(DownloadUnit unit, string stagingRoot, string version,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var provider = ProviderOf(unit.Owner.Source);
        // The label is created by the owner's action and carries its network condition through every retry.
        var intent = OutboundIntent.SelectedDownload(unit.WifiOnly);
        var lines = runtime.RunAsync(intent, provider, YtDlpProtocol.Arguments(unit, stagingRoot), stagingRoot, version, cancellationToken);
        await using var enumerator = lines.GetAsyncEnumerator(cancellationToken);
        string? lastError = null;
        while (true)
        {
            EngineEvent? item;
            try
            {
                if (!await enumerator.MoveNextAsync().ConfigureAwait(false))
                {
                    break;
                }

                var line = enumerator.Current;
                item = YtDlpProtocol.Parse(line.Text, line.Stream == ExtractorStream.Stderr);
                if (line.Text.StartsWith("ERROR:", StringComparison.Ordinal))
                {
                    lastError = line.Text;
                }
            }
            catch (ExtractorProcessException exception)
            {
                var (error, code) = lastError is null ? (EngineError.Other, "exit_" + exception.ExitCode) : YtDlpProtocol.Classify(lastError);
                logger.LogInformation("Download process ended with {ExitCode} ({Code}).", exception.ExitCode, code);
                throw new EngineFailedException(error, code);
            }
            catch (OutboundWifiRequiredException)
            {
                throw new EngineFailedException(EngineError.Transient, "wifi_required");
            }
            catch (OutboundServiceDisabledException)
            {
                throw new EngineFailedException(EngineError.Blocked, "service_disabled");
            }
            catch (OutboundBlockedException)
            {
                throw new EngineFailedException(EngineError.Blocked, "outbound_blocked");
            }

            if (item is not null)
            {
                yield return item;
            }
        }
    }

    /// <summary>
    /// The provider of a source name stored in the job.
    /// </summary>
    /// <param name="source">
    /// The stored name.
    /// </param>
    /// <returns>
    /// The provider; an unknown name is another site of the extractor.
    /// </returns>
    public static OutboundProvider ProviderOf(string? source)
    {
        return Enum.TryParse<OutboundProvider>(source, out var provider) && Enum.IsDefined(provider) ? provider : OutboundProvider.ExtractorSite;
    }
}
