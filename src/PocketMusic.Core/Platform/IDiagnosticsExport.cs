namespace PocketMusic.Core.Platform;

/// <summary>
/// «Экспорт диагностики»: hands a text report to the owner (the system share sheet on Android).
/// </summary>
public interface IDiagnosticsExport
{
    /// <summary>
    /// Offers the report for saving or sending.
    /// </summary>
    /// <param name="report">
    /// Text of the report.
    /// </param>
    /// <param name="hidePathsAndChannels">
    /// Replace local file paths and channel names in the exported text.
    /// </param>
    void Export(string report, bool hidePathsAndChannels = true);
}
