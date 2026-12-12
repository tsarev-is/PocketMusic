using PocketMusic.Core.Platform;

namespace PocketMusic.Core.Sources.Imports;

/// <summary>
/// Captures a granted document stream while it is readable. History parsing and CSV column
/// selection can then reopen the private copy after the document grant expires.
/// </summary>
public sealed class HistoryExportCache(IAppDirectories directories, IPublishFileSystem files)
{
    private readonly object _cleanupLock = new();
    private bool _clearedPreviousCopies;

    internal void ClearPreviousCopies() => PrepareFolder();

    private string PrepareFolder()
    {
        var folder = Path.Combine(directories.CacheDirectory, "history-import");
        lock (_cleanupLock)
        {
            files.CreateDirectory(folder);
            if (!_clearedPreviousCopies)
            {
                foreach (var entry in files.List(folder).Where(entry => !entry.IsDirectory))
                    files.Delete(entry.Path);
                _clearedPreviousCopies = true;
            }
        }
        return folder;
    }

    /// <summary>
    /// Copies a selected document, or a shared document recognized as a history export.
    /// Returns null when a share belongs to the audio intake.
    /// </summary>
    public async Task<string?> CopyAsync(Stream input, string name, bool shared)
    {
        var prefix = new byte[64];
        var read = await input.ReadAtLeastAsync(prefix, prefix.Length, throwOnEndOfStream: false).ConfigureAwait(false);
        if (shared && !ShareIntake.LooksLikeExport(prefix.AsSpan(0, read), name))
            return null;

        var extension = Path.GetExtension(name);
        var archive = extension.Equals(".zip", StringComparison.OrdinalIgnoreCase)
            || (read >= 2 && prefix[0] == (byte)'P' && prefix[1] == (byte)'K');
        var path = Path.Combine(PrepareFolder(), Guid.NewGuid().ToString("N") + (archive ? ".zip" : extension));
        try
        {
            await using (var output = files.OpenWrite(path))
            {
                await output.WriteAsync(prefix.AsMemory(0, read)).ConfigureAwait(false);
                await input.CopyToAsync(output).ConfigureAwait(false);
            }
            if (!shared || !archive || ExportReader.IsHistoryFile(path))
                return path;
        }
        catch
        {
            files.Delete(path);
            throw;
        }

        files.Delete(path);
        return null;
    }
}
