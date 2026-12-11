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
    Task<int> RunAsync(string versionDirectory, bool compiled, IReadOnlyList<string> args,
        string stagingDir, Action<ExtractorLine> onLine, CancellationToken cancellationToken,
        Action? checkBeforeStart = null, ExtractorStopMode stopMode = ExtractorStopMode.Graceful);
}

internal enum ExtractorStopMode { Graceful, Immediate }
