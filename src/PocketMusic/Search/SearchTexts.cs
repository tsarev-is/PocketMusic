using PocketMusic.Core.Presentation;
using PocketMusic.Core.Text;

namespace PocketMusic.Search;

/// <summary>
/// Interface texts of the search screen («трек», «исполнитель», «плейлист», «скрыть»).
/// </summary>
public static class SearchTexts
{
    /// <summary>
    /// Placeholder of the query field.
    /// </summary>
    public const string Placeholder = "Исполнитель, альбом, трек или текст";

    /// <summary>
    /// Accessible name of the field.
    /// </summary>
    public const string FieldName = "Поиск в коллекции";

    /// <summary>
    /// Name of the button that clears the field.
    /// </summary>
    public const string Clear = "Очистить";

    /// <summary>
    /// Name of the microphone button.
    /// </summary>
    public const string Voice = "Голосовой ввод";

    /// <summary>
    /// Text of the field while the phone listens.
    /// </summary>
    public const string Listening = "Слушаю…";

    /// <summary>
    /// Chip «Всё».
    /// </summary>
    public const string ChipAll = "Всё";

    /// <summary>
    /// Chip «Исполнители».
    /// </summary>
    public const string ChipArtists = "Исполнители";

    /// <summary>
    /// Chip «Альбомы».
    /// </summary>
    public const string ChipAlbums = "Альбомы";

    /// <summary>
    /// Chip «Треки».
    /// </summary>
    public const string ChipTracks = "Треки";

    /// <summary>
    /// Chip «Плейлисты».
    /// </summary>
    public const string ChipPlaylists = "Плейлисты";

    /// <summary>
    /// Chip «Тексты».
    /// </summary>
    public const string ChipLyrics = "Тексты";

    /// <summary>
    /// Section «В текстах»: its title, the button of a result, and what it says while the index of the lyrics is built.
    /// </summary>
    public const string InLyrics = "В текстах", PlayFromLine = "Играть с этой строки", LyricsIndexing = "Индекс текстов строится";

    /// <summary>
    /// The chip «Тексты» without results.
    /// </summary>
    public const string NoLyricsFound = "В текстах ничего не найдено";

    /// <summary>
    /// The button of the empty chip «Тексты»: «Найти „группа крови“ в сети».
    /// </summary>
    /// <param name="query">
    /// The query.
    /// </param>
    /// <returns>
    /// The label.
    /// </returns>
    public static string FindInNetwork(string query) => $"Найти „{query}“ в сети";

    /// <summary>
    /// What TalkBack reads for a result of «В текстах»: «Трек „Группа крови“, Кино, в тексте: „Группа крови на рукаве“».
    /// </summary>
    /// <param name="title">
    /// The title of the track.
    /// </param>
    /// <param name="artist">
    /// The artists.
    /// </param>
    /// <param name="line">
    /// The found line.
    /// </param>
    /// <param name="reason">
    /// Why the track cannot be played, or <see langword="null"/>.
    /// </param>
    /// <returns>
    /// The phrase.
    /// </returns>
    public static string SpeakLyricsHit(string title, string artist, string line, string? reason = null) =>
        $"Трек „{title}“, {artist}, в тексте: „{line}“" + (reason is null ? string.Empty : ", " + reason);

    /// <summary>
    /// What TalkBack reads for «Играть с этой строки» of a result.
    /// </summary>
    /// <param name="title">
    /// The title of the track.
    /// </param>
    /// <returns>
    /// The phrase.
    /// </returns>
    public static string SpeakPlayFromLine(string title) => PlayFromLine + ": " + title;

    /// <summary>
    /// Heading of the best result.
    /// </summary>
    public const string BestResult = "Лучший результат";

    /// <summary>
    /// Section of folders.
    /// </summary>
    public const string Folders = "Папки";

    /// <summary>
    /// Button of a section that has more results.
    /// </summary>
    public const string ShowAll = "Показать все";

    /// <summary>
    /// Button that plays the best result.
    /// </summary>
    public const string Play = "Играть";

    /// <summary>
    /// Section of recent queries.
    /// </summary>
    public const string RecentQueries = "Недавние запросы";

    /// <summary>
    /// Section of recently opened objects.
    /// </summary>
    public const string RecentObjects = "Недавно открытое";

    /// <summary>
    /// Section of genre tiles.
    /// </summary>
    public const string Genres = "Жанры";

    /// <summary>
    /// Button that clears the history.
    /// </summary>
    public const string ClearHistory = "Очистить историю";

    /// <summary>
    /// Title of the confirmation sheet.
    /// </summary>
    public const string ClearHistoryTitle = "Очистить историю поиска?";

    /// <summary>
    /// Text of the confirmation sheet.
    /// </summary>
    public const string ClearHistoryText = "Недавние запросы и недавно открытое будут удалены. Это нельзя отменить.";

    /// <summary>
    /// Confirming button of the sheet.
    /// </summary>
    public const string ClearConfirm = "Очистить";

    /// <summary>
    /// Cancelling button of the sheet.
    /// </summary>
    public const string Cancel = "Отмена";

    /// <summary>
    /// Title while the index is being built and nothing was found.
    /// </summary>
    public const string IndexingTitle = "Коллекция ещё индексируется";

    /// <summary>
    /// Explanation while the index is being built and nothing was found.
    /// </summary>
    public const string IndexingText = "Результаты появятся, когда поиск будет готов.";

    /// <summary>
    /// Line above results that may be incomplete.
    /// </summary>
    public const string IndexingPartial = "Коллекция ещё индексируется. Результаты могут быть неполными";

    /// <summary>
    /// Hint of the «Ничего не найдено» state.
    /// </summary>
    public const string NothingFoundHint = "Проверьте написание или попробуйте другое слово.";

    /// <summary>
    /// Button of the «Ничего не найдено» state.
    /// </summary>
    public const string ClearQuery = "Очистить запрос";

    /// <summary>
    /// Title of the state of an empty collection.
    /// </summary>
    public const string CollectionEmptyTitle = "Коллекция пуста";

    /// <summary>
    /// Explanation of the state of an empty collection.
    /// </summary>
    public const string CollectionEmptyText = "Добавьте файлы, и они появятся в поиске.";

    /// <summary>
    /// Button of the state of an empty collection.
    /// </summary>
    public const string AddFiles = "Добавить файлы";

    /// <summary>
    /// Title of the error state.
    /// </summary>
    public const string ErrorTitle = "Не удалось выполнить поиск";

    /// <summary>
    /// Explanation of the error state.
    /// </summary>
    public const string ErrorText = "Музыка продолжает играть. Попробуйте ещё раз.";

    /// <summary>
    /// Button of the error state.
    /// </summary>
    public const string Retry = "Повторить";

    /// <summary>
    /// Message when the microphone is not allowed.
    /// </summary>
    public const string NoMicrophone = "Нет доступа к микрофону";

    /// <summary>
    /// Message when the phone cannot recognise speech on the device.
    /// </summary>
    public const string VoiceUnavailable = "Голосовой ввод недоступен без офлайн-распознавания";

    /// <summary>
    /// Message when nothing was recognised.
    /// </summary>
    public const string NothingHeard = "Не удалось распознать речь";

    /// <summary>
    /// Title of a search state, for example «Ничего не найдено по „qwzx“».
    /// </summary>
    /// <param name="query">
    /// The query.
    /// </param>
    /// <returns>
    /// The title.
    /// </returns>
    public static string NothingFound(string query) => $"Ничего не найдено по „{query}“";

    /// <summary>
    /// Name of the source of a queue started from the results, for «Играет из …».
    /// </summary>
    /// <param name="query">
    /// The query.
    /// </param>
    /// <returns>
    /// The name.
    /// </returns>
    public static string PlayingFrom(string query) => $"поиска „{query.Trim()}“";

    /// <summary>
    /// Name of the button that removes a recent query.
    /// </summary>
    /// <param name="query">
    /// The query.
    /// </param>
    /// <returns>
    /// The name.
    /// </returns>
    public static string RemoveQuery(string query) => $"Удалить запрос „{query}“";

    /// <summary>
    /// Name of a «Показать все» button.
    /// </summary>
    /// <param name="section">
    /// The section.
    /// </param>
    /// <returns>
    /// The name.
    /// </returns>
    public static string ShowAllName(string section) => $"{ShowAll}: {section}";

    /// <summary>
    /// Second line of an artist.
    /// </summary>
    /// <param name="albums">
    /// Number of albums.
    /// </param>
    /// <param name="tracks">
    /// Number of tracks.
    /// </param>
    /// <returns>
    /// The text.
    /// </returns>
    public static string ArtistLine(int albums, int tracks) => $"{RuPlural.Album.Count(albums)} · {RuPlural.Track.Count(tracks)}";

    /// <summary>
    /// Second line of an album.
    /// </summary>
    /// <param name="artist">
    /// The album artist.
    /// </param>
    /// <param name="date">
    /// The release date as tagged.
    /// </param>
    /// <returns>
    /// The text.
    /// </returns>
    public static string AlbumLine(string artist, string? date)
    {
        var year = date is { Length: >= 4 } && int.TryParse(date.AsSpan(0, 4), out var parsed) ? parsed.ToString(System.Globalization.CultureInfo.InvariantCulture) : null;
        return string.Join(" · ", new[] { artist, year }.Where(s => !string.IsNullOrEmpty(s)));
    }

    /// <summary>
    /// Phrase TalkBack reads for an artist.
    /// </summary>
    /// <param name="name">
    /// The name.
    /// </param>
    /// <returns>
    /// The phrase.
    /// </returns>
    public static string SpeakArtist(string name) => $"Исполнитель {name}";

    /// <summary>
    /// Phrase TalkBack reads for an album.
    /// </summary>
    /// <param name="title">
    /// The title.
    /// </param>
    /// <param name="artist">
    /// The album artist.
    /// </param>
    /// <returns>
    /// The phrase.
    /// </returns>
    public static string SpeakAlbum(string title, string artist) =>
        string.IsNullOrEmpty(artist) ? $"Альбом {title}" : $"Альбом {title}, исполнитель {artist}";

    /// <summary>
    /// Phrase TalkBack reads for a track.
    /// </summary>
    /// <param name="title">
    /// The title.
    /// </param>
    /// <param name="artist">
    /// The artists.
    /// </param>
    /// <param name="duration">
    /// The duration.
    /// </param>
    /// <param name="reason">
    /// Why the track cannot be played, or <see langword="null"/>.
    /// </param>
    /// <returns>
    /// The phrase.
    /// </returns>
    public static string SpeakTrack(string title, string artist, TimeSpan duration, string? reason) =>
        TrackSpeech.Format(title, artist, duration, TrackState.Idle, reason);

    /// <summary>
    /// Phrase TalkBack reads for a playlist.
    /// </summary>
    /// <param name="name">
    /// The name.
    /// </param>
    /// <param name="tracks">
    /// Number of tracks.
    /// </param>
    /// <returns>
    /// The phrase.
    /// </returns>
    public static string SpeakPlaylist(string name, int tracks) => $"Плейлист {name}, {RuPlural.Track.Count(tracks)}";

    /// <summary>
    /// Phrase TalkBack reads for a folder.
    /// </summary>
    /// <param name="name">
    /// The name.
    /// </param>
    /// <param name="tracks">
    /// Number of tracks.
    /// </param>
    /// <returns>
    /// The phrase.
    /// </returns>
    public static string SpeakFolder(string name, int tracks) => $"Папка {name}, {RuPlural.Track.Count(tracks)}";

    /// <summary>
    /// Phrase TalkBack reads for a genre tile.
    /// </summary>
    /// <param name="name">
    /// The genre.
    /// </param>
    /// <param name="tracks">
    /// Number of tracks.
    /// </param>
    /// <returns>
    /// The phrase.
    /// </returns>
    public static string SpeakGenre(string name, int tracks) => $"Жанр {name}, {RuPlural.Track.Count(tracks)}";
}
