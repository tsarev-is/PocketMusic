using PocketMusic.Core.Library.Import;
using PocketMusic.DesignSystem;
using PocketMusic.Resources;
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
    private readonly PocketMusic.Core.Library.Health.ImportHold? _hold;
    private readonly PocketMusic.Shell.SheetPresenter? _sheets;

    public ImportSummaryPresenter(ImportService import, SnackbarQueue snackbars, ImportSheetViewModel sheet, IImportNavigator navigator,
        PocketMusic.Core.Library.Health.ImportHold? hold = null, PocketMusic.Shell.SheetPresenter? sheets = null)
    {
        _hold = hold;
        _sheets = sheets;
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
        if (summary.Held > 0 && _hold is not null)
        {
            UiThread.Post(() => ShowHeld(summary));
            return;
        }

        if (Message(summary) is { } message)
        {
            _snackbars.Show(message);
        }
    }

    /// <summary>
    /// The summary of a batch with better copies: the sheet with the choice; without a shell, the snackbar of what was added.
    /// </summary>
    /// <param name="summary">
    /// What the batch did.
    /// </param>
    internal void ShowHeld(ImportSummary summary)
    {
        var added = summary.Added + summary.Failed + summary.Skipped > 0 ? ImportTexts.Summary(summary.Added, summary.Failed, summary.Skipped) : null;
        PocketMusic.DesignSystem.Controls.BottomSheet? sheet = null;
        sheet = PocketMusic.Health.ImportHoldSheet.Create(summary.Held, added, () => Choose(true), () => Choose(false), Close);
        if (_sheets?.Show(sheet) != true)
        {
            _snackbars.Show(new SnackbarMessage(HealthTexts.BetterCopiesFound(summary.Held)));
        }

        void Close()
        {
            if (_sheets?.Host is { } host && host.Current == sheet)
            {
                host.TryCloseTop();
            }
        }

        void Choose(bool replace)
        {
            Close();
            _ = Task.Run(async () =>
            {
                SnackbarMessage message;
                try
                {
                    var result = await _hold!.ChooseAsync(summary.BatchId, replace).ConfigureAwait(false);
                    var text = result.Failed > 0 ? HealthTexts.Failed
                        : !replace ? FileSwapTexts.TracksAdded
                        : result.Replaced == 1 ? HealthTexts.CopyReplaced : FileSwapTexts.CopiesReplaced;
                    message = new SnackbarMessage(text, result.Swaps.Count > 0 ? new ChoiceUndo(this, result.Swaps) : null);
                }
                catch (Exception exception) when (exception is not OutOfMemoryException)
                {
                    message = new SnackbarMessage(HealthTexts.Failed);
                }

                UiThread.Post(() => _snackbars.Show(message));
            });
        }
    }

    // «Отменить» of «Заменить копиями лучше»: the previous files come back.
    private sealed class ChoiceUndo(ImportSummaryPresenter presenter, IReadOnlyList<long> swaps) : IUndoableOperation
    {
        public void Undo() => _ = Task.Run(async () =>
        {
            var undone = false;
            try
            {
                undone = await presenter._hold!.UndoAsync(swaps).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                undone = false;
            }

            UiThread.Post(() => presenter._snackbars.Show(new SnackbarMessage(undone ? Strings.SettingsRestored : HealthTexts.Failed)));
        });
    }
}
