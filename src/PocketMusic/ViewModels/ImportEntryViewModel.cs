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

    public ImportEntryViewModel(ImportService import, IImportPicker picker, FolderStepViewModel folders, ILogger<ImportEntryViewModel> logger,
        SnackbarQueue? messages = null)
    {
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
            _logger.LogError(exception, "The chosen files could not be taken.");
            UiThread.Run(() => _messages?.Show(new(Resources.Strings.LibActionFailed)));
        }
    }

    [RelayCommand]
    private void FindMusic()
    {
        _folders.OpenRescan();
    }
}
