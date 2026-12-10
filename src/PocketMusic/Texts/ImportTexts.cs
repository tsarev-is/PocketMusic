using PocketMusic.Core.Library.Import;
using PocketMusic.Core.Text;

namespace PocketMusic.Texts;

/// <summary>
/// Interface texts of the file import.
/// </summary>
public static class ImportTexts
{
    /// <summary>
    /// Title of the import sheet.
    /// </summary>
    public const string SheetTitle = "Импорт";

    /// <summary>
    /// The button that removes the finished lines from the sheet.
    /// </summary>
    public const string Clear = "Очистить";

    /// <summary>
    /// The button that tries a failed file again.
    /// </summary>
    public const string Retry = "Повторить";

    /// <summary>
    /// The action that opens the imported track or its album.
    /// </summary>
    public const string Open = "Открыть";

    /// <summary>
    /// The action of the summary that has errors.
    /// </summary>
    public const string Details = "Подробнее";

    /// <summary>
    /// The sheet has nothing to show.
    /// </summary>
    public const string SheetEmpty = "Импортов пока нет";

    /// <summary>
    /// Announced when a batch starts.
    /// </summary>
    public const string Started = "Импорт начался";

    /// <summary>
    /// Announced when a batch has ended.
    /// </summary>
    public const string Finished = "Импорт завершён";

    /// <summary>
    /// Summary when nothing new came.
    /// </summary>
    public const string AllAlreadyInLibrary = "Все файлы уже в коллекции";

    /// <summary>
    /// Name of the menu button of the main screen.
    /// </summary>
    public const string More = "Ещё";

    /// <summary>
    /// Title of the menu that opens from it.
    /// </summary>
    public const string MenuTitle = "Добавить музыку";

    /// <summary>
    /// The «Добавить файлы» entry of the menu and the empty state.
    /// </summary>
    public const string AddFiles = "Добавить файлы";

    /// <summary>
    /// The «Найти музыку на телефоне» entry.
    /// </summary>
    public const string FindMusic = "Найти музыку на телефоне";

    /// <summary>
    /// The name of a file the sender did not name.
    /// </summary>
    public const string UnknownFile = "Файл из другого приложения";

    /// <summary>
    /// Title of the first-run step.
    /// </summary>
    public const string FoldersTitle = "Где музыка";

    /// <summary>
    /// The search is running.
    /// </summary>
    public const string Searching = "Ищем музыку на телефоне…";

    /// <summary>
    /// The search found folders.
    /// </summary>
    public const string FoundHint = "Выберите, что сделать с каждой папкой.";

    /// <summary>
    /// The search found nothing.
    /// </summary>
    public const string NothingFound = "Музыки вне коллекции не найдено";

    /// <summary>
    /// The button that moves a folder into the collection.
    /// </summary>
    public const string Move = "Перенести в коллекцию";

    /// <summary>
    /// The button that copies a folder into the collection.
    /// </summary>
    public const string Copy = "Скопировать в коллекцию";

    /// <summary>
    /// The button that leaves a folder as it is.
    /// </summary>
    public const string Leave = "Оставить как есть";

    /// <summary>
    /// The button that confirms the choice.
    /// </summary>
    public const string Start = "Начать импорт";

    /// <summary>
    /// The button that skips the first-run step.
    /// </summary>
    public const string Skip = "Пропустить";

    /// <summary>
    /// The same button in the rescan mode.
    /// </summary>
    public const string Close = "Закрыть";

    /// <summary>
    /// The button of the empty result in the rescan mode.
    /// </summary>
    public const string Done = "Готово";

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
        return $"Импорт: {RuNumber.Format(processed)} из {RuNumber.Format(total)}";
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
        return $"Ошибки импорта: {RuNumber.Format(errors)} · {Details}";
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

        var verb = RuPlural.File.Form(files) == RuPlural.File.One ? "ждёт" : "ждут";
        return $"{RuPlural.File.Count(files)} {verb} импорта";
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
        var verb = RuPlural.Track.Form(added) == RuPlural.Track.One ? "Добавлен" : "Добавлено";
        var text = $"{verb} {RuPlural.Track.Count(added)}";
        if (failed > 0)
        {
            var withErrors = new RuPlural("с ошибкой", "с ошибками", "с ошибками");
            text += $", {RuNumber.Format(failed)} {withErrors.Form(failed)}";
        }

        if (skipped > 0)
        {
            var skippedForms = new RuPlural("пропущен", "пропущено", "пропущено");
            text += $", {RuNumber.Format(skipped)} {skippedForms.Form(skipped)}";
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
        return $"И ещё {RuNumber.Format(count)}";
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
            return Reason(row.Reason, row.Detail) + "\nСкачайте архив заново в MP3 320 или FLAC — на Bandcamp формат выбирается при скачивании";
        return row.State switch
        {
            ImportItemState.Receiving or ImportItemState.Staged => "В очереди",
            ImportItemState.WaitingAccess => "Ждёт доступа",
            ImportItemState.Extracting => "Распаковывается",
            ImportItemState.Publishing => "Копируется",
            ImportItemState.Done => row.Reason is { Length: > 0 } warning ? "Готово. " + Reason(warning, row.Detail) : "Готово",
            ImportItemState.AlreadyInLibrary when row.Reason == ImportReasons.SourceNotRemoved => Reason(row.Reason, row.Detail),
            ImportItemState.Duplicate or ImportItemState.AlreadyInLibrary => Reason(ImportReasons.AlreadyInLibrary, null),
            ImportItemState.Failed when row.Reason == ImportReasons.NoSpace && !row.HasStaging => "Не хватает места. Освободите место и отправьте файл ещё раз",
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
            ImportReasons.UnsupportedFormat => "Формат не поддерживается",
            ImportReasons.Unreadable => "Файл повреждён или не читается",
            ImportReasons.NoSpace => "Не хватает места",
            ImportReasons.ReceiveFailed => "Не удалось получить файл. Поделитесь им ещё раз",
            ImportReasons.SourceMissing => "Файл не найден",
            ImportReasons.Lost => "Файл потерян при импорте",
            ImportReasons.ZipCorrupt => "Архив повреждён",
            ImportReasons.ZipEncrypted => "Архив защищён паролем",
            ImportReasons.ZipLimits => "Архив превышает ограничения",
            ImportReasons.SourceNotRemoved => string.IsNullOrEmpty(detail) ? "Оригиналы не удалены" : $"Исходный файл не удалён: {detail}",
            ImportReasons.AlreadyInLibrary => "Уже в коллекции",
            ImportReasons.NotAudio => "Не музыка",
            ImportReasons.NestedArchive => "Вложенный архив пропущен",
            ImportReasons.UnsafePath => "Файл с недопустимым путём пропущен",
            _ => "Не удалось импортировать",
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
        return $"{folder.Name}: {RuPlural.File.Count(folder.FileCount)}, {RuSize.Format(folder.TotalBytes)}";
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

        var text = $"Не хватает места: нужно {RuSize.Format(estimate.NeededBytes)}, свободно {RuSize.Format(estimate.FreeBytes)}.";
        return estimate.SuggestMove ? text + " Выберите «Перенести»." : text;
    }
}
