using Avalonia.Platform.Storage;
using PocketMusic.Core.Platform;
using PocketMusic.Resources;

namespace PocketMusic.Views;

/// <summary>
/// The system file picker (<c>ACTION_OPEN_DOCUMENT</c> on Android) through Avalonia: several files, audio and ZIP archives.
/// </summary>
public sealed class AvaloniaImportPicker : IImportPicker
{
    private static FilePickerFileType Music => new(Strings.Import_PickerType)
    {
        MimeTypes = ["audio/*", "application/ogg", "video/webm", "application/zip", "application/x-zip-compressed"],
        Patterns = ["*.mp3", "*.m4a", "*.aac", "*.flac", "*.ogg", "*.opus", "*.webm", "*.zip"],
    };

    /// <summary>
    /// Gets the window the system picker is opened from; the main screen gives its own when it is shown.
    /// </summary>
    internal PickerWindow Window { get; } = new();

    /// <inheritdoc />
    public async Task<IReadOnlyList<PickedFile>> PickAsync()
    {
        var files = await Window.OpenAsync(new FilePickerOpenOptions
        {
            AllowMultiple = true,
            FileTypeFilter = [Music],
        });
        return files
            .Select(file => new PickedFile(file.Path.IsAbsoluteUri ? file.Path.AbsoluteUri : file.Path.OriginalString, file.Name, null))
            .ToList();
    }

    /// <inheritdoc />
    public async Task<string?> PickFolderAsync()
    {
        if (Window.Top?.StorageProvider is not { CanPickFolder: true } storage)
            return null;
        var folders = await storage.OpenFolderPickerAsync(new());
        return folders.Count > 0 ? folders[0].TryGetLocalPath() : null;
    }
}
