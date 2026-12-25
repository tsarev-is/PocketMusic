using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Logging;
using PocketMusic.Core.Library.Import;
using PocketMusic.Core.Platform;
using PocketMusic.DesignSystem;
using PocketMusic.Texts;

namespace PocketMusic.ViewModels;

/// <summary>
/// The entry points of the import on the main screen: «Добавить файлы» and «Найти музыку на телефоне».
/// </summary>
public sealed partial class ImportEntryViewModel
{
    private readonly ImportService _import;
    private readonly IImportPicker _picker;
    private readonly FolderStepViewModel _folders;
    private readonly ILogger<ImportEntryViewModel> _logger;
    private readonly SnackbarQueue? _messages;
    private readonly FolderFinder? _finder;

    public ImportEntryViewModel(ImportService import, IImportPicker picker, FolderStepViewModel folders, ILogger<ImportEntryViewModel> logger,
        SnackbarQueue? messages = null, FolderFinder? finder = null)
    {
        _finder = finder;
        _messages = messages;
        _import = import;
        _picker = picker;
        _folders = folders;
        _logger = logger;
    }

    [RelayCommand]
    private async Task AddFilesAsync()
    {
        try
        {
            var picked = await _picker.PickAsync().ConfigureAwait(false);

            // A cancelled choice creates no batch and says nothing.
            if (picked.Count == 0)
            {
                return;
            }

            var sources = picked.Select(p => new ImportSource(p.Reference, p.DisplayName, p.Size)).ToList();
            await _import.ReceiveAsync(ImportOrigin.Picker, sources).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            Fail(exception);
        }
    }

    [RelayCommand]
    private async Task AddFolderAsync()
    {
        try
        {
            if (await _picker.PickFolderAsync().ConfigureAwait(false) is { } folder)
                await AddAsync([folder]).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            Fail(exception);
        }
    }

    /// <summary>
    /// Copies files and whole folders of this computer into the library; the originals stay where they are.
    /// </summary>
    /// <param name="paths">
    /// Absolute paths, for example of what was dropped on the window.
    /// </param>
    /// <returns>
    /// A task that completes when everything is queued.
    /// </returns>
    internal async Task AddAsync(IReadOnlyList<string> paths)
    {
        try
        {
            var folders = await Task.Run(() => paths.Where(Directory.Exists).Select(path => _finder?.Read(path)).OfType<FoundFolder>().ToList()).ConfigureAwait(false);
            // As an address, the way the picker names files: a bare path inside Inbox is an original the import may clear away.
            var files = paths.Where(File.Exists).Select(path => new ImportSource(new Uri(path).AbsoluteUri, Path.GetFileName(path), new FileInfo(path).Length)).ToList();
            if (files.Count == 0 && folders.All(folder => folder.FileCount == 0))
            {
                UiThread.Run(() => _messages?.Show(new(Resources.Strings.Import_NothingNew)));
                return;
            }

            await _import.ImportFoldersAsync([.. folders.Select(folder => new FolderChoice(folder, FolderAction.Copy))]).ConfigureAwait(false);
            await _import.ReceiveAsync(ImportOrigin.Picker, files).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            Fail(exception);
        }
    }

    private void Fail(Exception exception)
    {
        _logger.LogError(exception, "The chosen files could not be taken.");
        UiThread.Run(() => _messages?.Show(new(Resources.Strings.LibActionFailed)));
    }

    [RelayCommand]
    private void FindMusic()
    {
        _folders.OpenRescan();
    }
}
