using Avalonia.Platform.Storage;
using PocketMusic.Core.Sources.Imports;
using PocketMusic.Imports;
using PocketMusic.Resources;

namespace PocketMusic.Views;

/// <summary>
/// The system document picker for one export. A content address is copied once so the column step can read it again.
/// </summary>
public sealed class AvaloniaHistoryFilePicker(HistoryExportCache cache) : IHistoryFilePicker
{
    private static FilePickerFileType Exports => new(Strings.HistoryImport_PickerType)
    {
        MimeTypes = ["application/zip", "application/json", "text/csv", "text/plain", "audio/x-mpegurl", "application/vnd.apple.mpegurl"],
        Patterns = ["*.zip", "*.json", "*.csv", "*.txt", "*.m3u", "*.m3u8"],
    };

    /// <summary>
    /// Gets the window the system picker is opened from; the main screen gives its own when it is shown.
    /// </summary>
    internal PickerWindow Window { get; } = new();

    /// <inheritdoc />
    public async Task<HistoryFileChoice?> PickAsync()
    {
        var files = await Window.OpenAsync(new FilePickerOpenOptions
        {
            AllowMultiple = false,
            FileTypeFilter = [Exports],
        }).ConfigureAwait(true);
        using var file = files.Count > 0 ? files[0] : null;
        if (file is null)
        {
            return null;
        }

        await using var input = await file.OpenReadAsync().ConfigureAwait(false);
        var path = await cache.CopyAsync(input, file.Name, shared: false).ConfigureAwait(false);
        return path is null ? null : new HistoryFileChoice(file.Name, path, DeleteAfterRead: true);
    }
}
