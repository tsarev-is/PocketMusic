using Microsoft.Extensions.Logging;
using PocketMusic.Core.Platform;
using PocketMusic.Core.Settings;
using PocketMusic.Settings;

namespace PocketMusic.Android.Storage;

/// <summary>
/// Uses the same diagnostic archive when a database problem prevents opening Settings.
/// </summary>
internal sealed class AndroidDiagnosticsExport(ISettingsDiagnostics archive, ISettingsStore settings,
    ILogger<AndroidDiagnosticsExport> logger) : IDiagnosticsExport
{
    public void Export(string report)
    {
        _ = ExportAsync(report);
    }

    private async Task ExportAsync(string report)
    {
        try
        {
            await archive.ExportAsync(settings.Get(SettingsKeys.ScrubExport), report).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            logger.LogWarning(exception, "The database update diagnostics could not be exported.");
        }
    }
}
