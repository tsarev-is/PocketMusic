using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PocketMusic.Core.Library.Import;
using PocketMusic.Texts;

namespace PocketMusic.ViewModels;

/// <summary>
/// One line of the «Импорт» sheet: the file, its state or reason, and the action that fits.
/// </summary>
public sealed partial class ImportRowViewModel : ObservableObject
{
    private readonly Func<ImportRow, Task> _retry;
    private readonly Action<ImportRow> _open;
    private readonly bool _canNavigate;

    public ImportRowViewModel(ImportRow row, Func<ImportRow, Task> retry, Action<ImportRow> open, bool canNavigate = true)
    {
        Row = row;
        _retry = retry;
        _open = open;
        _canNavigate = canNavigate;
    }

    /// <summary>
    /// The snapshot line.
    /// </summary>
    public ImportRow Row { get; private set; }

    /// <summary>
    /// Name of the file.
    /// </summary>
    public string Name => string.IsNullOrWhiteSpace(Row.Name) ? ImportTexts.UnknownFile : Row.Name;

    /// <summary>
    /// State or reason.
    /// </summary>
    public string StatusText => ImportTexts.RowText(Row);

    /// <summary>
    /// What a screen reader says for the line as a whole.
    /// </summary>
    public string AccessibleName => $"{Name}, {StatusText}";

    /// <summary>
    /// Whether «Повторить» is shown.
    /// </summary>
    public bool CanRetry => Row.CanRetry;

    /// <summary>
    /// Whether «Открыть» is shown: the host has a screen to open, the file is in the collection and its track is known.
    /// </summary>
    public bool CanOpen => _canNavigate && Row.TrackId is not null && Row.State is ImportItemState.Done or ImportItemState.AlreadyInLibrary;

    /// <summary>
    /// Whether tapping the row can retry or open the import.
    /// </summary>
    public bool CanActivate => CanRetry || CanOpen;

    /// <summary>
    /// Text of «Повторить».
    /// </summary>
    public string RetryText => ImportTexts.Retry;

    /// <summary>
    /// Text of «Открыть».
    /// </summary>
    public string OpenText => ImportTexts.Open;

    /// <summary>
    /// Takes a newer snapshot of the same file: the line stays, its texts change, and a focus on it is not lost.
    /// </summary>
    /// <param name="row">
    /// The new line of the same item.
    /// </param>
    public void Update(ImportRow row)
    {
        if (row == Row)
        {
            return;
        }

        Row = row;
        OnPropertyChanged(string.Empty);
    }

    [RelayCommand]
    private Task RetryAsync()
    {
        return _retry(Row);
    }

    [RelayCommand]
    private void Open()
    {
        _open(Row);
    }

    [RelayCommand]
    private async Task ActivateAsync()
    {
        if (CanRetry && RetryCommand.CanExecute(null)) await RetryCommand.ExecuteAsync(null);
        else if (CanOpen) Open();
    }
}
