using PocketMusic.Core.Library.Import;
using PocketMusic.DesignSystem;
using PocketMusic.Texts;

namespace PocketMusic.ViewModels;

/// <summary>
/// Turns the end of a batch into the summary snackbar: «Добавлено 12 треков · Открыть», the same with failures and
/// «Подробнее», or «Все файлы уже в коллекции». It has no undo, so a snackbar with «Отменить» is shown before it.
/// </summary>
public sealed class ImportSummaryPresenter : IDisposable
{
    private readonly ImportService _import;
    private readonly SnackbarQueue _snackbars;
    private readonly ImportSheetViewModel _sheet;
    private readonly IImportNavigator _navigator;

    public ImportSummaryPresenter(ImportService import, SnackbarQueue snackbars, ImportSheetViewModel sheet, IImportNavigator navigator)
    {
        _import = import;
        _snackbars = snackbars;
        _sheet = sheet;
        _navigator = navigator;
        _import.BatchFinished += OnBatchFinished;
    }

    /// <inheritdoc />
    public void Dispose()
    {
        _import.BatchFinished -= OnBatchFinished;
    }

    /// <summary>
    /// The snackbar for a summary.
    /// </summary>
    /// <param name="summary">
    /// What the batch did.
    /// </param>
    /// <returns>
    /// The message, or <see langword="null"/> when there is nothing to say.
    /// </returns>
    public SnackbarMessage? Message(ImportSummary summary)
    {
        if (summary.OriginalsKept)
        {
            return new SnackbarMessage(
                ImportTexts.Summary(summary.Added, summary.Failed, summary.Skipped) + ". " + ImportTexts.Reason(ImportReasons.SourceNotRemoved, null),
                ActionLabel: ImportTexts.Details,
                Action: () => _ = _sheet.OpenAsync());
        }

        if (summary.Added == 0 && summary.Failed == 0 && summary.Skipped == 0)
        {
            return summary.AlreadyInLibrary > 0 ? new SnackbarMessage(ImportTexts.AllAlreadyInLibrary) : null;
        }

        // Failures and skipped files are not hidden in the totals: the summary names them, and «Подробнее» opens the sheet with
        // the reason of each.
        if (summary.Failed > 0 || summary.Skipped > 0)
        {
            return new SnackbarMessage(
                ImportTexts.Summary(summary.Added, summary.Failed, summary.Skipped),
                ActionLabel: ImportTexts.Details,
                Action: () => _ = _sheet.OpenAsync());
        }

        if (!_navigator.CanOpen)
        {
            return new SnackbarMessage(ImportTexts.Summary(summary.Added, 0));
        }

        return new SnackbarMessage(
            ImportTexts.Summary(summary.Added, 0),
            ActionLabel: ImportTexts.Open,
            Action: () => _navigator.OpenTracks(summary.TrackIds, summary.ReleaseIds));
    }

    private void OnBatchFinished(object? sender, ImportSummary summary)
    {
        if (Message(summary) is { } message)
        {
            _snackbars.Show(message);
        }
    }
}
