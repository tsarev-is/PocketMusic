using PocketMusic.Core.Sources.Imports;
using PocketMusic.Core.Text;

namespace PocketMusic.Texts;

internal static class AccountTransferTexts
{
    internal const string Transfer = "Перенести библиотеку";
    internal const string History = "Импорт истории";
    internal const string Vk = "VK · Архив данных";
    internal const string VkHelp = "На vk.com/data_protection запросите архив данных. Отметьте раздел с музыкой, остальные можно не отмечать. Архив готовится от нескольких часов до нескольких дней, ссылка на скачивание действует недолго. Приложение в VK не входит.";
    internal const string VkNoHistory = "В архиве VK нет истории прослушиваний";
    internal const string VkGaps = "Альбомов и исполнителей в архиве VK нет";
    internal const string Structure = "Отчёт о структуре";
    internal const string Spotify = "Spotify · Данные аккаунта";
    internal const string Takeout = "YouTube Music · Google Takeout";
    internal const string SpotifyHelp = "На spotify.com откройте «Аккаунт», затем «Конфиденциальность» и «Данные аккаунта». Если страница не открывается, напишите на privacy@spotify.com. Архив готовится несколько дней.";
    internal const string TakeoutHelp = "На takeout.google.com выберите «YouTube и YouTube Music». Включите плейлисты, музыкальную библиотеку и подписки, затем скачайте архив ZIP.";
    internal const string TakeoutGaps = "Сохранённые альбомы и чужие плейлисты YouTube Music в Takeout не входят";
    internal const string HistoryNotice = "История в архиве не переносится · Импорт истории";
    internal const string Empty = "В архиве нет библиотеки для переноса";
    internal const string HistoryOnly = "В архиве нет библиотеки · Это история прослушиваний";
    internal const string Unrecognized = "Не похоже на выгрузку Spotify или Google Takeout";
    internal const string Damaged = "Архив повреждён · Скачайте его заново";
    internal const string Interrupted = "Перенос прерван · Начать снова";
    internal const string NothingNew = "Нового нет";
    internal const string SelectItems = "Отметьте, что перенести";
    internal const string PreviouslySkipped = "Ранее пропущено";
    internal const string PreviouslyRemoved = "Ранее удалено";
    internal const string Heart = "Отметить любимым";
    internal const string Wishlist = "Недостающее в желаемое";
    internal const string SavedFilter = "Сохранённые в сервисах";
    internal const string RemoveImport = "Удалить импортированное";
    internal const string FollowDisclosure = "Если идентификатор исполнителя (MBID) неизвестен, приложение отправит имя в MusicBrainz для выбора исполнителя. "
        + "Если совпадений несколько, приложение запросит в MusicBrainz релизы до пяти исполнителей по их MBID, "
        + "а в Cover Art Archive получит обложки по идентификаторам групп релизов. "
        + "Раз в сутки по Wi-Fi радар проверяет новые релизы по MBID. Без MBID проверка ждёт вашего выбора. "
        + "Архив и идентификаторы Spotify и YouTube остаются на телефоне. Автозагрузка выключена.";
    internal const string ImportedArtists = "Из Spotify / YouTube Music";

    internal static string Problem(LibraryExport export, bool vk = false) => export.Problem switch
    {
        ExportProblem.VkNoMusic => "В архиве нет музыки · Запросите архив заново и отметьте раздел с музыкой",
        ExportProblem.VkUnknownFormat => "Не удалось разобрать музыку в архиве · Возможно, VK изменил формат",
        ExportProblem.Unrecognized when vk => "Не похоже на архив данных VK",
        ExportProblem.Unsafe when export.Kind == ExportArchiveKind.VkArchive => "Архив повреждён или небезопасен",
        ExportProblem.None when export.Kind == ExportArchiveKind.VkArchive => "В архиве нет музыки для переноса",
        ExportProblem.Corrupt => Damaged,
        ExportProblem.Unsafe => "Не удалось открыть архив · Превышены ограничения или есть защищённые файлы",
        ExportProblem.Unrecognized => Unrecognized,
        _ when export.Empty && export.HasHistory => HistoryOnly,
        _ => Empty,
    };

    internal static string Summary(TransferPreviewNumbers numbers, ExportArchiveKind kind)
    {
        var takeout = kind == ExportArchiveKind.Takeout;
        var parts = new List<string>
        {
            numbers.Playlists == 0 ? "Плейлистов в архиве нет" : RuPlural.Playlist.Count(numbers.Playlists),
        };
        if (numbers.Playlists > 0)
        {
            parts.Add(RuPlural.Track.Count(numbers.Found) + " найдено");
            parts.Add(RuNumber.Format(numbers.Review) + " проверьте");
            parts.Add(RuNumber.Format(numbers.Missing) + " нет в коллекции");
        }
        if (takeout)
            parts.Add(numbers.Saved == 0 ? "Сохранённых песен в архиве нет" :
                new RuPlural("сохранённая песня", "сохранённые песни", "сохранённых песен").Count(numbers.Saved));
        else
            parts.Add(numbers.Saved == 0 ? "Сохранённых треков в архиве нет" : RuNumber.Format(numbers.Saved) + " сохранённых");
        if (kind == ExportArchiveKind.VkArchive)
            return string.Join(" · ", parts);
        parts.Add(numbers.Albums == 0 ? "Альбомов в архиве нет" :
            RuPlural.Album.Count(numbers.Albums) + $" ({RuNumber.Format(numbers.OwnedAlbums)} есть, {RuNumber.Format(numbers.Albums - numbers.OwnedAlbums)} нет)");
        if (takeout)
            parts.Add(numbers.Artists == 0 ? "Подписок в архиве нет" :
                new RuPlural("подписка", "подписки", "подписок").Count(numbers.Artists));
        else
            parts.Add(numbers.Artists == 0 ? "Исполнителей в архиве нет" : RuPlural.Artist.Count(numbers.Artists));
        return string.Join(" · ", parts);
    }

    internal static string Skipped(int pages, int rows)
    {
        var parts = new List<string>();
        if (pages > 0) parts.Add(new RuPlural("страница", "страницы", "страниц").Count(pages));
        if (rows > 0) parts.Add(new RuPlural("строка", "строки", "строк").Count(rows));
        return "Пропущено: " + string.Join(", ", parts);
    }

    internal static string ResultCounts(TransferCounts counts, bool includeSkipped = true)
    {
        var parts = new List<string>();
        if (counts.Playlists > 0) parts.Add(RuPlural.Playlist.Count(counts.Playlists));
        if (counts.Tracks > 0) parts.Add(RuPlural.Track.Count(counts.Tracks));
        if (counts.Albums > 0) parts.Add(RuPlural.Album.Count(counts.Albums));
        if (counts.Artists > 0) parts.Add(RuPlural.Artist.Count(counts.Artists));
        if (counts.Hearts > 0) parts.Add("В «Любимое» " + RuNumber.Format(counts.Hearts));
        if (counts.Wishes > 0) parts.Add("В «Желаемое» " + RuNumber.Format(counts.Wishes));
        if (includeSkipped && counts.SkippedPages + counts.SkippedRows > 0)
            parts.Add(Skipped(counts.SkippedPages, counts.SkippedRows));
        return parts.Count == 0 ? "Выбор сохранён" : string.Join(" · ", parts);
    }

    internal static string SavedIn(string source) => "Сохранён в " + AccountTransferService.SourceName(source);
}
