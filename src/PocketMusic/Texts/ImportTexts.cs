using PocketMusic.Core.Library.Import;
using PocketMusic.Core.Text;
using PocketMusic.Resources;

namespace PocketMusic.Texts;

/// <summary>
/// Interface texts of the file import.
/// </summary>
public static class ImportTexts
{
    /// <summary>
    /// Title of the import sheet.
    /// </summary>
    public static string SheetTitle => Strings.Import_SheetTitle;

    /// <summary>
    /// The button that removes the finished lines from the sheet.
    /// </summary>
    public static string Clear => Strings.Import_Clear;

    /// <summary>
    /// The button that tries a failed file again.
    /// </summary>
    public static string Retry => Strings.Import_Retry;

    /// <summary>
    /// The action that opens the imported track or its album.
    /// </summary>
    public static string Open => Strings.Import_Open;

    /// <summary>
    /// The action of the summary that has errors.
    /// </summary>
    public static string Details => Strings.Import_Details;

    /// <summary>
    /// The sheet has nothing to show.
    /// </summary>
    public static string SheetEmpty => Strings.Import_SheetEmpty;

    /// <summary>
    /// Announced when a batch starts.
    /// </summary>
    public static string Started => Strings.Import_Started;

    /// <summary>
    /// Announced when a batch has ended.
    /// </summary>
    public static string Finished => Strings.Import_Finished;

    /// <summary>
    /// Summary when nothing new came.
    /// </summary>
    public static string AllAlreadyInLibrary => Strings.Import_AllAlreadyInLibrary;

    /// <summary>
    /// Name of the menu button of the main screen.
    /// </summary>
    public static string More => Strings.Import_More;

    /// <summary>
    /// Title of the menu that opens from it.
    /// </summary>
    public static string MenuTitle => Strings.Import_MenuTitle;

    /// <summary>
    /// The «Добавить файлы» entry of the menu and the empty state.
    /// </summary>
    public static string AddFiles => Strings.Import_AddFiles;

    /// <summary>
    /// The «Найти музыку на телефоне» entry.
    /// </summary>
    public static string FindMusic => Strings.Import_FindMusic;

    /// <summary>
    /// The name of a file the sender did not name.
    /// </summary>
    public static string UnknownFile => Strings.Import_UnknownFile;

    /// <summary>
    /// Title of the first-run step.
    /// </summary>
    public static string FoldersTitle => Strings.Import_FoldersTitle;

    /// <summary>
    /// What the search does and what skipping it means.
    /// </summary>
    public static string SearchHint => Strings.Import_SearchHint;

    /// <summary>
    /// The search broke off.
    /// </summary>
    public static string SearchFailed => Strings.Import_SearchFailed;

    /// <summary>
    /// The search is running.
    /// </summary>
    public static string Searching => Strings.Import_Searching;

    /// <summary>
    /// The search found folders.
    /// </summary>
    public static string FoundHint => Strings.Import_FoundHint;

    /// <summary>
    /// The search found nothing.
    /// </summary>
    public static string NothingFound => Strings.Import_NothingFound;

    /// <summary>
    /// The button that moves a folder into the collection.
    /// </summary>
    public static string Move => Strings.Import_Move;

    /// <summary>
    /// The button that copies a folder into the collection.
    /// </summary>
    public static string Copy => Strings.Import_Copy;

    /// <summary>
    /// The button that leaves a folder as it is.
    /// </summary>
    public static string Leave => Strings.Import_Leave;

    /// <summary>
    /// The button that confirms the choice.
    /// </summary>
    public static string Start => Strings.Import_Start;

    /// <summary>
    /// The button that skips the first-run step.
    /// </summary>
    public static string Skip => Strings.Import_Skip;

    /// <summary>
    /// The same button in the rescan mode.
    /// </summary>
    public static string Close => Strings.Import_Close;

    /// <summary>
    /// The button of the empty result in the rescan mode.
    /// </summary>
    public static string Done => Strings.Import_Done;

    /// <summary>
    /// «Импорт: 3 из 12».
    /// </summary>
    /// <param name="processed">
    /// Files that reached an end.
    /// </param>
    /// <param name="total">
    /// Files of the running batches.
    /// </param>
    /// <returns>
    /// The text of the strip.
    /// </returns>
    public static string Progress(int processed, int total)
    {
        return Loc.Format(Strings.Import_Progress, TextFormat.Number(processed), TextFormat.Number(total));
    }

    /// <summary>
    /// «Ошибки импорта: 2 · Подробнее».
    /// </summary>
    /// <param name="errors">
    /// Failed files the owner has not seen.
    /// </param>
    /// <returns>
    /// The text of the strip.
    /// </returns>
    public static string Errors(int errors)
    {
        return Loc.Format(Strings.Import_Errors, TextFormat.Number(errors), Details);
    }

    /// <summary>
    /// «3 файла ждут импорта».
    /// </summary>
    /// <param name="files">
    /// Files that wait for the access.
    /// </param>
    /// <returns>
    /// The text, empty for zero.
    /// </returns>
    public static string PendingFiles(int files)
    {
        if (files <= 0)
        {
            return string.Empty;
        }

        return Loc.Count("Import.PendingFiles", files);
    }

    /// <summary>
    /// «Добавлено 12 треков», with the failures and the skipped files: «Добавлено 5 треков, 2 с ошибками, 1 пропущен».
    /// </summary>
    /// <param name="added">
    /// Tracks the batch added.
    /// </param>
    /// <param name="failed">
    /// Files that failed.
    /// </param>
    /// <param name="skipped">
    /// Files that were skipped (a readme of an archive, a format the app does not take).
    /// </param>
    /// <returns>
    /// The text of the summary.
    /// </returns>
    public static string Summary(int added, int failed, int skipped = 0)
    {
        var text = Loc.Format(Loc.Plural("Import.Added").Form(added), Nouns.Track.Count(added));
        if (failed > 0)
        {
            text += ", " + Loc.Count("Import.Failed", failed);
        }

        if (skipped > 0)
        {
            text += ", " + Loc.Count("Import.Skipped", skipped);
        }

        return text;
    }

    /// <summary>
    /// «И ещё 1 800» under the lines of a big import.
    /// </summary>
    /// <param name="count">
    /// Lines that are not listed.
    /// </param>
    /// <returns>
    /// The text.
    /// </returns>
    public static string MoreRows(int count)
    {
        return Loc.Format(Strings.Import_MoreRows, TextFormat.Number(count));
    }

    /// <summary>
    /// What a line of the sheet says about its file.
    /// </summary>
    /// <param name="row">
    /// The line.
    /// </param>
    /// <returns>
    /// The state or the reason.
    /// </returns>
    public static string RowText(ImportRow row)
    {
        if (row.ArchiveFormatHint)
            return Reason(row.Reason, row.Detail) + "\n" + Strings.Import_ArchiveFormatHint;
        return row.State switch
        {
            ImportItemState.Receiving or ImportItemState.Staged => Strings.Import_Queued,
            ImportItemState.WaitingAccess => Strings.Import_WaitingAccess,
            ImportItemState.Extracting => Strings.Import_Extracting,
            ImportItemState.Publishing => Strings.Import_Publishing,
            ImportItemState.Done => row.Reason is { Length: > 0 } warning ? Loc.Format(Strings.Import_DoneWithWarning, Reason(warning, row.Detail)) : Done,
            ImportItemState.AlreadyInLibrary when row.Reason == ImportReasons.SourceNotRemoved => Reason(row.Reason, row.Detail),
            ImportItemState.Duplicate or ImportItemState.AlreadyInLibrary => Reason(ImportReasons.AlreadyInLibrary, null),
            ImportItemState.Failed when row.Reason == ImportReasons.NoSpace && !row.HasStaging => Strings.Import_NoSpaceResend,
            ImportItemState.Skipped or ImportItemState.Failed when row.Detail == ImportReasons.SourceNotRemoved =>
                Reason(row.Reason, null) + ". " + Reason(ImportReasons.SourceNotRemoved, null),
            ImportItemState.Skipped or ImportItemState.Failed => Reason(row.Reason, row.Detail),
            _ => string.Empty,
        };
    }

    /// <summary>
    /// The text of a reason code.
    /// </summary>
    /// <param name="reason">
    /// The code, one of <see cref="ImportReasons"/>.
    /// </param>
    /// <param name="detail">
    /// The detail that goes with it (the path of an undeleted source).
    /// </param>
    /// <returns>
    /// The text.
    /// </returns>
    public static string Reason(string? reason, string? detail)
    {
        return reason switch
        {
            ImportReasons.UnsupportedFormat => Strings.Import_ReasonUnsupportedFormat,
            ImportReasons.Unreadable => Strings.Import_ReasonUnreadable,
            ImportReasons.NoSpace => Strings.Import_ReasonNoSpace,
            ImportReasons.ReceiveFailed => Strings.Import_ReasonReceiveFailed,
            ImportReasons.SourceMissing => Strings.Import_ReasonSourceMissing,
            ImportReasons.Lost => Strings.Import_ReasonLost,
            ImportReasons.ZipCorrupt => Strings.Import_ReasonZipCorrupt,
            ImportReasons.ZipEncrypted => Strings.Import_ReasonZipEncrypted,
            ImportReasons.ZipLimits => Strings.Import_ReasonZipLimits,
            ImportReasons.SourceNotRemoved => string.IsNullOrEmpty(detail) ? Strings.Import_ReasonOriginalsNotRemoved : Loc.Format(Strings.Import_ReasonSourceNotRemoved, detail),
            ImportReasons.AlreadyInLibrary => Strings.Import_ReasonAlreadyInLibrary,
            ImportReasons.NotAudio => Strings.Import_ReasonNotAudio,
            ImportReasons.NestedArchive => Strings.Import_ReasonNestedArchive,
            ImportReasons.UnsafePath => Strings.Import_ReasonUnsafePath,
            _ => Strings.Import_ReasonFailed,
        };
    }

    /// <summary>
    /// The line of a folder of the first-run step: «Download/Music: 120 файлов, 1,2 ГБ».
    /// </summary>
    /// <param name="folder">
    /// The folder.
    /// </param>
    /// <returns>
    /// The text.
    /// </returns>
    public static string FolderLine(FoundFolder folder)
    {
        return $"{folder.Name}: {Nouns.File.Count(folder.FileCount)}, {TextFormat.Size(folder.TotalBytes)}";
    }

    /// <summary>
    /// The warning when copying does not fit.
    /// </summary>
    /// <param name="estimate">
    /// The estimate of the choice.
    /// </param>
    /// <returns>
    /// The text; empty when it fits.
    /// </returns>
    public static string SpaceWarning(FolderSpaceEstimate estimate)
    {
        if (estimate.Fits)
        {
            return string.Empty;
        }

        var text = Loc.Format(Strings.Import_SpaceWarning, TextFormat.Size(estimate.NeededBytes), TextFormat.Size(estimate.FreeBytes));
        return estimate.SuggestMove ? text + " " + Strings.Import_SpaceSuggestMove : text;
    }
}
