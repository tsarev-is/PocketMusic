using Microsoft.Extensions.Logging;
using PocketMusic.Core.Platform;
using PocketMusic.Settings;

namespace PocketMusic.Android.Storage;

/// <summary>
/// Uses the same diagnostic archive when a database problem prevents opening Settings.
/// </summary>
internal sealed class AndroidDiagnosticsExport(ISettingsDiagnostics archive,
    ILogger<AndroidDiagnosticsExport> logger) : IDiagnosticsExport
{
    public void Export(string report, bool hidePathsAndChannels = true)
    {
        _ = ExportAsync(report, hidePathsAndChannels);
    }

    private async Task ExportAsync(string report, bool hidePathsAndChannels)
    {
        try
        {
            await archive.ExportAsync(hidePathsAndChannels, report).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            logger.LogWarning(exception, "The database update diagnostics could not be exported.");
        }
    }
}
