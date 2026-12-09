using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PocketMusic.Core.Library.Import;
using PocketMusic.Core.Platform;
using PocketMusic.Texts;

namespace PocketMusic.ViewModels;

/// <summary>
/// The strip «Импорт: N из M» or «Ошибки импорта: K · Подробнее»; a tap opens the sheet. The screen reader hears only the
/// start and the end of a batch.
/// </summary>
public sealed partial class ImportStatusStripViewModel : ObservableObject, IDisposable
{
    private readonly ImportProgressService _progress;
    private readonly IAccessibilityAnnouncer _announcer;
    private bool _wasActive;

    [ObservableProperty]
    private bool _isVisible;

    [ObservableProperty]
    private string _text = string.Empty;

    public ImportStatusStripViewModel(ImportProgressService progress, IAccessibilityAnnouncer announcer, ImportSheetViewModel sheet)
    {
        _progress = progress;
        _announcer = announcer;
        Sheet = sheet;
        _progress.Changed += OnProgressChanged;
        Apply(_progress.Current);
    }

    /// <summary>
    /// The sheet the strip opens.
    /// </summary>
    public ImportSheetViewModel Sheet { get; }

    /// <inheritdoc />
    public void Dispose()
    {
        _progress.Changed -= OnProgressChanged;
    }

    [RelayCommand]
    private Task OpenAsync()
    {
        return Sheet.OpenAsync();
    }

    private void OnProgressChanged(object? sender, ImportSnapshot snapshot)
    {
        UiThread.Run(() => Apply(snapshot));
    }

    private void Apply(ImportSnapshot snapshot)
    {
        if (snapshot.IsActive)
        {
            Text = ImportTexts.Progress(snapshot.Processed, snapshot.Total);
        }
        else if (snapshot.UnseenErrors > 0)
        {
            Text = ImportTexts.Errors(snapshot.UnseenErrors);
        }
        else
        {
            Text = string.Empty;
        }

        IsVisible = Text.Length > 0;
        if (snapshot.IsActive != _wasActive)
        {
            _wasActive = snapshot.IsActive;
            _announcer.Announce(snapshot.IsActive ? ImportTexts.Started : ImportTexts.Finished);
        }
    }
}
