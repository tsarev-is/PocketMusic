using Avalonia.Controls;
using Avalonia.Platform.Storage;
using PocketMusic.Core.Platform;

namespace PocketMusic.Views;

/// <summary>
/// The system file picker (<c>ACTION_OPEN_DOCUMENT</c> on Android) through Avalonia: several files, audio and ZIP archives.
/// </summary>
public sealed class AvaloniaImportPicker : IImportPicker
{
    private static readonly FilePickerFileType Music = new("Музыка и архивы")
    {
        MimeTypes = ["audio/*", "application/ogg", "video/webm", "application/zip", "application/x-zip-compressed"],
        Patterns = ["*.mp3", "*.m4a", "*.aac", "*.flac", "*.ogg", "*.opus", "*.webm", "*.zip"],
    };

    private TopLevel? _top;

    /// <summary>
    /// Tells the picker which top level opens the system window; the main screen does it when it is shown.
    /// </summary>
    /// <param name="top">
    /// The top level, or <see langword="null"/> when the screen is gone.
    /// </param>
    public void Attach(TopLevel? top)
    {
        _top = top;
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<PickedFile>> PickAsync()
    {
        var storage = _top?.StorageProvider;
        if (storage is null || !storage.CanOpen)
        {
            return [];
        }

        var files = await storage.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            AllowMultiple = true,
            FileTypeFilter = [Music],
        });
        return files
            .Select(file => new PickedFile(file.Path.IsAbsoluteUri ? file.Path.AbsoluteUri : file.Path.OriginalString, file.Name, null))
            .ToList();
    }
}
