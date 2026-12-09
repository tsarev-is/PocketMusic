using System.IO.Compression;
using System.Text;
using System.Text.Json;

namespace PocketMusic.Core.Diagnostics;

/// <summary>
/// The metadata included alongside the local diagnostic log.
/// </summary>
public sealed record DiagnosticInfo(string Version, long VersionCode, int DatabaseSchema, string AndroidVersion, int Sdk,
    string Manufacturer, string Model, IReadOnlyList<string> Abi, string? OpenBackupStatus, string? PrivateBackupStatus, string? DatabaseUpdateReport = null);

/// <summary>
/// Exports only diagnostic metadata and the bounded local log.
/// </summary>
public sealed class DiagnosticsArchive(FileLoggerProvider logs, string directory)
{
    /// <summary>
    /// Writes a new diagnostic archive and returns its local path.
    /// </summary>
    public async Task<string> BuildAsync(DiagnosticInfo info, bool scrub)
    {
        var snapshot = await logs.SnapshotAsync().ConfigureAwait(false);
        return await Task.Run(() =>
        {
            Directory.CreateDirectory(directory);
            var path = Path.Combine(directory, $"diag-{DateTime.UtcNow:yyyyMMdd-HHmmssfff}-{Guid.NewGuid():N}.zip");
            try
            {
                using var archive = ZipFile.Open(path, ZipArchiveMode.Create);
                using (var stream = archive.CreateEntry("info.json").Open())
                {
                    if (info.DatabaseUpdateReport is { } report)
                    {
                        report = LogRedactor.Secrets(report);
                        info = info with { DatabaseUpdateReport = scrub ? LogRedactor.PathsAndNames(report) : report };
                    }
                    JsonSerializer.Serialize(stream, info, DiagnosticJson.Default.DiagnosticInfo);
                }

                foreach (var (name, bytes) in snapshot)
                {
                    using var stream = archive.CreateEntry("logs/" + name).Open();
                    using var writer = new StreamWriter(stream, Encoding.UTF8);
                    using var reader = new StringReader(Encoding.UTF8.GetString(bytes));
                    while (reader.ReadLine() is { } line)
                    {
                        try
                        {
                            if (JsonSerializer.Deserialize(line, DiagnosticJson.Default.DiagnosticEntry) is not { } entry) continue;
                            writer.WriteLine(JsonSerializer.Serialize(scrub ? LogRedactor.Scrub(entry) : entry, DiagnosticJson.Default.DiagnosticEntry));
                        }
                        catch (JsonException)
                        {
                            // A process killed during a write can leave a partial line.
                        }
                    }
                }
                return path;
            }
            catch
            {
                File.Delete(path);
                throw;
            }
        }).ConfigureAwait(false);
    }

    /// <summary>
    /// Removes exports older than the cutoff, or all exports when no cutoff is supplied.
    /// </summary>
    public void Clean(DateTimeOffset? cutoff = null)
    {
        if (!Directory.Exists(directory)) return;
        foreach (var file in Directory.EnumerateFiles(directory, "diag-*.zip"))
        {
            if (cutoff is null || File.GetLastWriteTimeUtc(file) <= cutoff.Value.UtcDateTime)
                File.Delete(file);
        }
    }
}
