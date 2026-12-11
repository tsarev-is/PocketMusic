namespace PocketMusic.Core.Analysis;

/// <summary>
/// Stable persisted outcomes of local audio analysis.
/// </summary>
public static class AnalysisState
{
    /// <summary>
    /// The file is waiting for measurement.
    /// </summary>
    public const string Pending = "pending";
    /// <summary>
    /// Measurement completed.
    /// </summary>
    public const string Done = "done";
    /// <summary>
    /// The stream is broken or repeatedly terminates the worker.
    /// </summary>
    public const string Failed = "failed";
    /// <summary>
    /// No decoder accepts the format.
    /// </summary>
    public const string Unsupported = "unsupported";
    /// <summary>
    /// The error code of a failed file whose decode was running when the process died. Only a manual retry takes it again.
    /// </summary>
    public const string AppExited = "app_exited";
}
