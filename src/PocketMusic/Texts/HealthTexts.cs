using PocketMusic.Core.Library.Health;
using PocketMusic.Core.Text;

namespace PocketMusic.Texts;

/// <summary>
/// The texts of «Здоровье библиотеки», its category lists, the group of duplicates and the tag editors.
/// </summary>
public static class HealthTexts
{
    /// <summary>
    /// The report and its states.
    /// </summary>
    internal const string Title = "Здоровье библиотеки",
        Ok = "В порядке",
        Clean = "Проблем не найдено",
        CleanHint = "Теги, обложки, файлы и тексты проверены",
        EmptyLibrary = "В библиотеке пока нет треков",
        EmptyLibraryHint = "Добавьте файлы, и отчёт проверит их",
        AddFiles = "Добавить файлы",
        LoadFailed = "Не удалось собрать отчёт",
        LoadFailedHint = "Попробуйте ещё раз",
        Retry = "Повторить",
        Loading = "Загрузка",
        More = "Действия",
        WaitingCharge = "ждёт зарядки",
        WaitingCool = "ждёт, пока телефон остынет",
        WaitingAccess = "ждёт доступа к папке",
        WaitingPause = "ждёт паузы в воспроизведении";

    /// <summary>
    /// The actions of the rows.
    /// </summary>
    internal const string EditTags = "Изменить теги",
        Recognize = "Распознать",
        FindCovers = "Найти обложки",
        ChooseCover = "Выбрать обложку",
        FindBetterCopy = "Найти копию лучше",
        ToTrash = "В корзину",
        CheckAgain = "Проверить снова",
        HideForFile = "Не показывать для этого файла",
        Hide = "Не показывать",
        FindCopy = "Найти копию",
        FindLyrics = "Найти тексты",
        FixTags = "Исправить теги",
        Enable = "Включить",
        Undo = "Отменить";

    /// <summary>
    /// The notes and messages of the categories.
    /// </summary>
    internal const string NeedsReview = "Нужна проверка",
        NotRecognized = "Не удалось распознать трек. Укажите теги вручную",
        RecognizeOffline = "Нет сети. Распознавание начнётся, когда появится подключение",
        Recognizing = "Распознаём трек",
        CoversDisabled = "Поиск обложек выключен в настройках",
        WaitingNetwork = "Ждёт сети",
        ServiceUnavailable = "Сервис недоступен · Повторить",
        NotInLrclib = "Текста нет в LRCLIB",
        HiddenFromReport = "Скрыто из отчёта",
        MovedToTrash = "Перемещено в корзину",
        CheckQueued = "Файл будет проверен снова",
        AlbumIncomplete = "В библиотеке не все треки этого издания. Сначала дополните альбом",
        NotDecodable = "Файл не декодируется",
        Rechecking = "Проверяется",
        Failed = "Не получилось. Попробуйте ещё раз",
        CategoryClean = "Проблем в этой категории нет",
        LyricsUnchecked = "Тексты этих треков ещё не искали";

    /// <summary>
    /// The group of possible duplicates.
    /// </summary>
    internal const string GroupTitle = "Возможно, это одно и то же",
        Listen = "Послушать",
        KeepThis = "Оставить эту",
        KeptOn = "выбрана основной",
        KeptOff = "не выбрана",
        Done = "Готово",
        DifferentTracks = "Это разные треки",
        GroupHidden = "Группа скрыта",
        GroupChanged = "Копии изменились. Выберите основную снова";

    /// <summary>
    /// The sheet «Найти копию лучше».
    /// </summary>
    internal const string BetterCopy = "Найти копию лучше",
        SearchingMore = "Ищем ещё",
        AlreadyGood = "Эта копия уже звучит хорошо",
        ShowOthers = "Показать другие копии",
        NoneBetter = "Лучшей копии не найдено",
        ToWishlist = "В желаемое",
        NoNetwork = "Нет сети. Проверьте подключение и повторите",
        DownloadAndReplace = "Скачать и заменить",
        YouRejected = "Вы отклонили",
        ReplaceQueued = "Добавлено в загрузки. Файл заменится после проверки",
        ReplaceAlreadyQueued = "Эта копия уже в загрузках",
        ReplaceChanged = "Файл трека изменился. Откройте поиск снова",
        ReplaceNoAccess = "Нет доступа к файлу трека",
        CopyReplaced = "Копия заменена",
        AlbumReplaced = "Альбом заменён",
        AlbumNotInCatalog = "Альбом не найден в каталоге исполнителя",
        CatalogUnavailable = "Каталог не ответил. Проверьте подключение и повторите";

    /// <summary>
    /// «Отклонённые (1)».
    /// </summary>
    /// <param name="count">
    /// Refused candidates.
    /// </param>
    /// <returns>
    /// The row.
    /// </returns>
    internal static string RejectedRow(int count) => $"Отклонённые ({RuNumber.Format(count)})";

    /// <summary>
    /// The hint of the summary of an import that found better copies.
    /// </summary>
    internal const string HeldHint = "Эти файлы лучше треков, которые уже есть. Пока вы не решите, они ждут в разделе «Нужна проверка»";

    /// <summary>
    /// «Найдены копии лучше для 10 треков».
    /// </summary>
    /// <param name="count">
    /// The files that wait.
    /// </param>
    /// <returns>
    /// The title.
    /// </returns>
    internal static string BetterCopiesFound(int count) =>
        $"Найдены копии лучше для {RuNumber.Format(count)} " + (count % 10 == 1 && count % 100 != 11 ? "трека" : "треков");

    /// <summary>
    /// «Заменить копиями лучше (10)».
    /// </summary>
    /// <param name="count">
    /// The files that wait.
    /// </param>
    /// <returns>
    /// The label.
    /// </returns>
    internal static string ReplaceWithBetter(int count) => $"Заменить копиями лучше ({RuNumber.Format(count)})";

    /// <summary>
    /// The summary of «Дополнить альбом».
    /// </summary>
    /// <param name="present">
    /// Tracks of the edition in the library now.
    /// </param>
    /// <param name="total">
    /// Tracks of the edition.
    /// </param>
    /// <returns>
    /// «Альбом дополнен: 10 из 10», or «Не найдено 1 трек».
    /// </returns>
    internal static string Completed(int present, int total) => present >= total
        ? $"Альбом дополнен: {RuNumber.Format(present)} из {RuNumber.Format(total)}"
        : "Не найдено " + RuPlural.Track.Count(total - present);

    /// <summary>
    /// The tag editors.
    /// </summary>
    internal const string TrackTags = "Изменить теги",
        AlbumTags = "Теги альбома",
        FieldTitle = "Название",
        FieldArtist = "Исполнитель",
        FieldAlbum = "Альбом",
        FieldAlbumArtist = "Исполнитель альбома",
        FieldYear = "Год",
        FieldTrack = "Номер трека",
        FieldDisc = "Номер диска",
        FieldGenre = "Жанр",
        FieldCover = "Обложка",
        PickCover = "Выбрать картинку",
        CoverChosen = "Новая обложка выбрана",
        Save = "Сохранить",
        Saving = "Сохраняем…",
        TitleRequired = "Укажите название",
        YearInvalid = "Год: четыре цифры",
        NumberInvalid = "Номер: целое число больше нуля",
        LibraryOnly = "Теги этого формата хранятся только в библиотеке",
        DiscardQuestion = "Не сохранять изменения?",
        Discard = "Не сохранять",
        KeepEditing = "Продолжить правку",
        TagsChanged = "Теги изменены",
        SavedWaitingAccess = "Теги сохранены. Файл обновится, когда появится доступ",
        FileMissing = "Не удалось изменить теги: файл не найден",
        FindFile = "Найти файл",
        NotAnImage = "Нужна картинка JPEG или PNG",
        Details = "Подробнее";

    /// <summary>
    /// The second line of a category row: what it checks. Every row has two lines, so that the skeletons and the counts are of one height.
    /// </summary>
    /// <param name="category">
    /// The category.
    /// </param>
    /// <returns>
    /// «Нет названия или исполнителя»…
    /// </returns>
    internal static string Hint(HealthCategory category) => category switch
    {
        HealthCategory.NoTags => "Нет названия или исполнителя",
        HealthCategory.LegacyTags => "Другие плееры могут показать названия нечитаемыми",
        HealthCategory.NoCover => "Альбомы без картинки",
        HealthCategory.Duplicates => "Одна запись в нескольких файлах",
        HealthCategory.Broken => "Файлы не читаются",
        HealthCategory.Upscale => "Сжатый звук в файле без потерь",
        HealthCategory.BelowTarget => "Хуже цели качества",
        HealthCategory.Unsupported => "Библиотека не читает эти файлы",
        _ => "Треки без текста песни",
    };

    /// <summary>
    /// The name of a category.
    /// </summary>
    /// <param name="category">
    /// The category.
    /// </param>
    /// <returns>
    /// «Без тегов», «Без обложки»…
    /// </returns>
    internal static string Name(HealthCategory category) => category switch
    {
        HealthCategory.NoTags => "Без тегов",
        HealthCategory.LegacyTags => "Теги в старой кодировке",
        HealthCategory.NoCover => "Без обложки",
        HealthCategory.Duplicates => "Возможные дубликаты",
        HealthCategory.Broken => "Битые файлы",
        HealthCategory.Upscale => "Подозрение на апскейл",
        HealthCategory.BelowTarget => "Ниже цели качества",
        HealthCategory.Unsupported => "Неподдерживаемые форматы",
        _ => "Нет текста",
    };

    /// <summary>
    /// The count of a category with its noun, for TalkBack: «12 альбомов».
    /// </summary>
    /// <param name="category">
    /// The category.
    /// </param>
    /// <param name="count">
    /// The count.
    /// </param>
    /// <returns>
    /// The phrase.
    /// </returns>
    internal static string Count(HealthCategory category, int count) => category switch
    {
        HealthCategory.NoCover => RuPlural.Album.Count(count),
        HealthCategory.Broken or HealthCategory.Upscale or HealthCategory.Unsupported => RuPlural.File.Count(count),
        _ => RuPlural.Track.Count(count),
    };

    /// <summary>
    /// «Анализ библиотеки: 1 240 из 5 000, часть проверок ещё не готова», or the reason it waits.
    /// </summary>
    /// <param name="done">
    /// Files analysed.
    /// </param>
    /// <param name="total">
    /// Files.
    /// </param>
    /// <param name="waiting">
    /// Why the analysis waits («ждёт зарядки»), or <see langword="null"/> while it runs.
    /// </param>
    /// <returns>
    /// The line.
    /// </returns>
    internal static string Analysis(long done, long total, string? waiting) => waiting is null
        ? $"Анализ библиотеки: {RuNumber.Format(done)} из {RuNumber.Format(total)}, часть проверок ещё не готова"
        : $"Анализ библиотеки: {RuNumber.Format(done)} из {RuNumber.Format(total)}, {waiting}";

    /// <summary>
    /// «проверено 1 240 из 5 000».
    /// </summary>
    /// <param name="done">
    /// Files analysed.
    /// </param>
    /// <param name="total">
    /// Files.
    /// </param>
    /// <returns>
    /// The caption.
    /// </returns>
    internal static string Checked(long done, long total) => $"проверено {RuNumber.Format(done)} из {RuNumber.Format(total)}";

    /// <summary>
    /// «Не проверено: 40».
    /// </summary>
    /// <param name="count">
    /// Tracks never looked up.
    /// </param>
    /// <returns>
    /// The caption.
    /// </returns>
    internal static string Unchecked(int count) => $"Не проверено: {RuNumber.Format(count)}";

    /// <summary>
    /// «Срез на 16 кГц, возможно из 128 кбит/с»: an observation, not a verdict.
    /// </summary>
    /// <param name="cutoffHz">
    /// The cutoff.
    /// </param>
    /// <returns>
    /// The caption.
    /// </returns>
    internal static string Cutoff(int cutoffHz)
    {
        var khz = RuNumber.Format(Math.Round(cutoffHz / 1000m, cutoffHz % 1000 == 0 ? 0 : 1));
        var source = cutoffHz switch
        {
            <= 11500 => "64",
            <= 15500 => "96",
            <= 16500 => "128",
            <= 17500 => "160",
            <= 18500 => "192",
            _ => "256",
        };
        return $"Срез на {khz} кГц, возможно из {source} кбит/с";
    }

    /// <summary>
    /// The reason of a track below the target.
    /// </summary>
    /// <param name="item">
    /// The row.
    /// </param>
    /// <returns>
    /// «AAC 128, ниже цели», «перекодировано из lossy» or «звук из клипа».
    /// </returns>
    internal static string Reason(HealthItem item) => item.Reason switch
    {
        BelowTargetReason.Clip => "звук из клипа",
        BelowTargetReason.Transcode => $"{item.Format}, перекодировано из lossy",
        _ => $"{item.Format}, ниже цели",
    };

    /// <summary>
    /// «Обложки: 5 из 12» or «Тексты: 5 из 12».
    /// </summary>
    /// <param name="kind">
    /// The batch.
    /// </param>
    /// <param name="done">
    /// Items looked at.
    /// </param>
    /// <param name="total">
    /// Items.
    /// </param>
    /// <returns>
    /// The line.
    /// </returns>
    internal static string BatchProgress(HealthBatchKind kind, int done, int total) =>
        $"{(kind == HealthBatchKind.Covers ? "Обложки" : "Тексты")}: {RuNumber.Format(done)} из {RuNumber.Format(total)}";

    /// <summary>
    /// «Найдено 10 обложек · 2 не найдено».
    /// </summary>
    /// <param name="kind">
    /// The batch.
    /// </param>
    /// <param name="found">
    /// Items with a result.
    /// </param>
    /// <param name="missing">
    /// Items without.
    /// </param>
    /// <returns>
    /// The summary.
    /// </returns>
    internal static string BatchDone(HealthBatchKind kind, int found, int missing)
    {
        var noun = kind == HealthBatchKind.Covers ? new RuPlural("обложка", "обложки", "обложек") : new RuPlural("текст", "текста", "текстов");
        var text = $"Найдено {noun.Count(found)}";
        return missing == 0 ? text : $"{text} · {RuNumber.Format(missing)} не найдено";
    }

    /// <summary>
    /// «альбом «Чёрный альбом»»: the release a copy of a source comes from.
    /// </summary>
    /// <param name="album">
    /// The album as the source names it.
    /// </param>
    /// <returns>
    /// The part of the row.
    /// </returns>
    internal static string FromAlbum(string album) => $"альбом «{album}»";

    /// <summary>
    /// «Исправляем теги: 12 из 150».
    /// </summary>
    /// <param name="done">
    /// The files behind.
    /// </param>
    /// <param name="total">
    /// The files of the press.
    /// </param>
    /// <returns>
    /// The line.
    /// </returns>
    internal static string TagsFixing(int done, int total) => $"Исправляем теги: {RuNumber.Format(done)} из {RuNumber.Format(total)}";

    /// <summary>
    /// The snackbar of «Исправить теги»: «Теги исправлены: 3» or «Теги исправлены: 2 · 1 не удалось».
    /// </summary>
    /// <param name="fixedCount">
    /// Files whose tags were written in Unicode.
    /// </param>
    /// <param name="failed">
    /// Files left as they were.
    /// </param>
    /// <returns>
    /// The snackbar.
    /// </returns>
    internal static string TagsFixed(int fixedCount, int failed) => fixedCount == 0
        ? "Не удалось исправить теги. Если трек играет, попробуйте позже"
        : failed == 0 ? $"Теги исправлены: {RuNumber.Format(fixedCount)}"
        : $"Теги исправлены: {RuNumber.Format(fixedCount)} · {RuNumber.Format(failed)} не удалось";

    /// <summary>
    /// «Перемещено в корзину: 1».
    /// </summary>
    /// <param name="count">
    /// Tracks moved.
    /// </param>
    /// <returns>
    /// The snackbar.
    /// </returns>
    internal static string Trashed(int count) => $"{MovedToTrash}: {RuNumber.Format(count)}";

    /// <summary>
    /// «Изменено 11 из 12 · 1 не удалось».
    /// </summary>
    /// <param name="changed">
    /// Files changed.
    /// </param>
    /// <param name="failed">
    /// Files not changed.
    /// </param>
    /// <returns>
    /// The message.
    /// </returns>
    internal static string Partial(int changed, int failed) =>
        $"Изменено {RuNumber.Format(changed)} из {RuNumber.Format(changed + failed)} · {RuNumber.Format(failed)} не удалось";

    /// <summary>
    /// «Подробнее: не изменены «Three», «Four»».
    /// </summary>
    /// <param name="titles">
    /// The tracks whose files kept their tags.
    /// </param>
    /// <returns>
    /// The message.
    /// </returns>
    internal static string FailedFiles(IEnumerable<string> titles) => $"{Details}: не изменены " + string.Join(", ", titles.Select(t => $"«{t}»"));

    /// <summary>
    /// The quality of a copy in a group: «MP3 320».
    /// </summary>
    /// <param name="copy">
    /// The copy.
    /// </param>
    /// <returns>
    /// The caption.
    /// </returns>
    internal static string Quality(DuplicateCopy copy)
    {
        var codec = copy.Codec switch
        {
            "opus" => "Opus",
            "vorbis" => "Vorbis",
            var other => other.ToUpperInvariant(),
        };
        return copy.Codec == "flac" || copy.BitrateKbps is null ? codec : $"{codec} {copy.BitrateKbps}";
    }

    /// <summary>
    /// Where a copy came from.
    /// </summary>
    /// <param name="source">
    /// <c>provenance.source</c>.
    /// </param>
    /// <returns>
    /// «Загрузка», «Поделиться»…
    /// </returns>
    internal static string Source(string source) => source switch
    {
        "download" => "загрузка",
        "share" => "«Поделиться»",
        "picker" => "файлы телефона",
        "inbox" => "Inbox",
        "folder_move" or "folder_copy" => "папка телефона",
        _ => "коллекция",
    };
}
