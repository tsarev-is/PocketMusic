using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Logging;
using PocketMusic.Core.Library.Import;
using PocketMusic.Core.Platform;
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

    public ImportEntryViewModel(ImportService import, IImportPicker picker, FolderStepViewModel folders, ILogger<ImportEntryViewModel> logger)
    {
        _import = import;
        _picker = picker;
        _folders = folders;
        _logger = logger;
    }

    /// <summary>
    /// Text of «Добавить файлы».
    /// </summary>
    public string AddFilesText => ImportTexts.AddFiles;

    /// <summary>
    /// Text of «Найти музыку на телефоне».
    /// </summary>
    public string FindMusicText => ImportTexts.FindMusic;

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
            _logger.LogError(exception, "The chosen files could not be taken.");
        }
    }

    [RelayCommand]
    private void FindMusic()
    {
        _folders.OpenRescan();
    }
}
