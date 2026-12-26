namespace PocketMusic.Core.Extractor;

public sealed record ExtractorVersion(string Id, string Number, bool IsBundled);

public enum ExtractorChannel { Stable, Nightly }

public enum ExtractorUpdateResult
{
    Current, Activated, NoNetwork, TryLater, MissingAsset, BadSignature, HashMismatch, SelfTestFailed,
    WaitingForNetwork, Rejected, Failed,
}

public enum ExtractionOutcome { Success, ExtractorBroken, Network, Blocked, Other }

public sealed record ExtractorCheck(DateTimeOffset Time, ExtractorUpdateResult Result, DateTimeOffset? StartedAt = null);
public sealed record ExtractorRollback(string From, string To, bool Automatic, DateTimeOffset? Time = null);

public sealed record ExtractorStatus(
    ExtractorVersion Active, ExtractorVersion? Previous, ExtractorChannel Channel, bool AutomaticUpdates,
    bool IsChecking, ExtractorCheck? LastCheck, ExtractorRollback? LastRollback, string PackagedVersionId)
{
    public bool CanRollback => Previous is not null || Active.Id != PackagedVersionId;
}

public enum ExtractorStream { Stdout, Stderr }
public sealed record ExtractorLine(ExtractorStream Stream, string Text);

public sealed class ExtractorProcessException(int exitCode) : IOException($"yt-dlp exited with code {exitCode}.")
{
    public int ExitCode { get; } = exitCode;

    /// <summary>
    /// The error line of the extractor, when the caller read it. It names the item, so it is not part of the message.
    /// </summary>
    public string? Error { get; init; }
}

public sealed class ExtractorInsufficientStorageException() : IOException("Not enough space to prepare the extractor.");

/// <summary>
/// Supplies version IDs from persisted unfinished download jobs, including paused and waiting jobs. The acquisition
/// store implements this port alongside writing the ID supplied by PinActiveVersionAsync to download_job.engine_version.
/// </summary>
public interface IExtractorVersionReferences
{
    Task<IReadOnlyCollection<string>> GetUnfinishedVersionsAsync(CancellationToken cancellationToken);
}

/// <summary>
/// Performs device-specific preparation and process launch. The version directory is immutable during a run.
/// </summary>
internal interface IExtractorHost
{
    Task PreparePythonAsync(CancellationToken cancellationToken);
    Task CompileAsync(string versionDirectory, CancellationToken cancellationToken);

    /// <summary>
    /// Runs yt-dlp with the arguments and relays its lines; returns its exit code.
    /// </summary>
    /// <param name="versionDirectory">
    /// The directory of the version.
    /// </param>
    /// <param name="compiled">
    /// Whether the bytecode of the version is used.
    /// </param>
    /// <param name="args">
    /// The arguments of yt-dlp.
    /// </param>
    /// <param name="stagingDir">
    /// The working directory of the run.
    /// </param>
    /// <param name="onLine">
    /// Hears every line of the output.
    /// </param>
    /// <param name="cancellationToken">
    /// Stops the run.
    /// </param>
    /// <param name="checkBeforeStart">
    /// Runs right before yt-dlp starts; throws to keep it back.
    /// </param>
    /// <param name="stopMode">
    /// How a cancelled run ends.
    /// </param>
    /// <param name="resident">
    /// Whether the owner waits for the run: it may go to the resident extractor, whose Python has imported yt-dlp already.
    /// </param>
    /// <param name="started">
    /// Hears that yt-dlp has the run: its process has started, or the resident extractor has taken the command.
    /// </param>
    /// <param name="quiet">
    /// Whether a process of its own gives way to the interface: a download, which nobody waits for by the second.
    /// </param>
    /// <returns>
    /// The exit code.
    /// </returns>
    Task<int> RunAsync(string versionDirectory, bool compiled, IReadOnlyList<string> args,
        string stagingDir, Action<ExtractorLine> onLine, CancellationToken cancellationToken,
        Action? checkBeforeStart = null, ExtractorStopMode stopMode = ExtractorStopMode.Graceful, bool resident = false, Action? started = null,
        bool quiet = false);

    /// <summary>
    /// Starts the resident extractor of a version ahead, when the platform has one.
    /// </summary>
    /// <param name="versionDirectory">
    /// The directory of the version.
    /// </param>
    /// <param name="cancellationToken">
    /// Gives up the preparation.
    /// </param>
    /// <returns>
    /// A task that completes when the process is started.
    /// </returns>
    Task WarmAsync(string versionDirectory, CancellationToken cancellationToken) => Task.CompletedTask;

    /// <summary>
    /// Ends the resident extractor: the system is short of memory.
    /// </summary>
    void Unload()
    {
    }
}

internal enum ExtractorStopMode { Graceful, Immediate }
