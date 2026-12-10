using System.Globalization;
using PocketMusic.Core.Playback;
using PocketMusic.Core.Text;

namespace PocketMusic.Texts;

/// <summary>
/// Interface texts of the app shell: tabs, mini player, «Сейчас играет», queue, home.
/// </summary>
public static class ShellTexts
{
    private static readonly CultureInfo Russian = CultureInfo.GetCultureInfo("ru-RU");

    /// <summary>
    /// Tab «Главная».
    /// </summary>
    public const string Home = "Главная";

    /// <summary>
    /// Tab «Поиск».
    /// </summary>
    public const string Search = "Поиск";

    /// <summary>
    /// Tab «Библиотека».
    /// </summary>
    public const string Library = "Библиотека";

    /// <summary>
    /// Role word TalkBack hears after a tab's name.
    /// </summary>
    public const string TabRole = "вкладка";

    /// <summary>
    /// The settings button of the home header.
    /// </summary>
    public const string Settings = "Настройки";

    /// <summary>
    /// The «Сейчас играет» page and the mini player.
    /// </summary>
    public const string NowPlaying = "Сейчас играет";

    /// <summary>
    /// The button that closes «Сейчас играет».
    /// </summary>
    public const string Collapse = "Свернуть";

    /// <summary>
    /// The «⋮» buttons.
    /// </summary>
    public const string More = "Ещё";

    /// <summary>
    /// Transport: next track.
    /// </summary>
    public const string Next = "Следующий";

    /// <summary>
    /// Transport: previous track.
    /// </summary>
    public const string Previous = "Предыдущий";

    /// <summary>
    /// The round button «Текст».
    /// </summary>
    public const string Lyrics = "Текст";

    /// <summary>
    /// The round button «Очередь» and the title of the queue sheet.
    /// </summary>
    public const string Queue = "Очередь";

    /// <summary>
    /// The round button «Вывод звука».
    /// </summary>
    public const string Output = "Вывод звука";

    /// <summary>
    /// Title of the sheet «О треке».
    /// </summary>
    public const string AboutTrack = "О треке";

    /// <summary>
    /// Menu: go to the album.
    /// </summary>
    public const string ToAlbum = "К альбому";

    /// <summary>
    /// Menu: go to the artist.
    /// </summary>
    public const string ToArtist = "К исполнителю";

    /// <summary>
    /// Menu: add to a playlist.
    /// </summary>
    public const string ToPlaylist = "В плейлист…";

    /// <summary>
    /// Menu: seek back 10 seconds.
    /// </summary>
    public const string SeekBack = "Перемотать на 10 с назад";

    /// <summary>
    /// Menu: seek forward 10 seconds.
    /// </summary>
    public const string SeekForward = "Перемотать на 10 с вперёд";

    /// <summary>
    /// Timer choices.
    /// </summary>
    public const string Timer15 = "15 мин", Timer30 = "30 мин", Timer45 = "45 мин", Timer60 = "60 мин", TimerEndOfTrack = "До конца трека",
        TimerOff = "Выключить таймер", TimerTitle = "Таймер сна", TimerIsOff = "выключен";

    /// <summary>
    /// Sections of the sheet «О треке».
    /// </summary>
    public const string FileSection = "Файл", FormatSection = "Формат", LoudnessSection = "Громкость";

    /// <summary>
    /// The MusicBrainz row of the sheet «О треке»: the states and the actions that fit them.
    /// </summary>
    public const string MusicBrainzSection = "MusicBrainz", MusicBrainzStatusLabel = "Статус", MusicBrainzRecordingLabel = "Запись", MusicBrainzReleaseLabel = "Релиз",
        MusicBrainzCoverLabel = "Обложка", MusicBrainzPending = "Ожидает", MusicBrainzFound = "Найдено", MusicBrainzNotFound = "Не найдено",
        MusicBrainzUnavailable = "Недоступен, попробуем позже", MusicBrainzNeedsReview = "Нужна проверка", MusicBrainzDisabled = "Выключено",
        MusicBrainzKept = "Оставлено как есть", MusicBrainzSearchAgain = "Искать снова", MusicBrainzKeep = "Оставить как есть",
        MusicBrainzEnable = "Включить", MusicBrainzChoose = "Выбрать: ", MusicBrainzCoverOff = "Не загружена: Cover Art Archive выключен";

    /// <summary>
    /// Loudness without ReplayGain tags.
    /// </summary>
    public const string LoudnessNoData = "Нет данных — без усиления";

    /// <summary>
    /// The loudness processor did not start.
    /// </summary>
    public const string LoudnessUnavailable = "Выравнивание громкости недоступно";

    /// <summary>
    /// Queue sections.
    /// </summary>
    public const string History = "Было", Upcoming = "Далее";

    /// <summary>
    /// Queue actions.
    /// </summary>
    public const string Remove = "Убрать", MoveUp = "Выше", MoveDown = "Ниже", Clear = "Очистить", SaveAsPlaylist = "Сохранить как плейлист";

    /// <summary>
    /// Empty «Далее».
    /// </summary>
    public const string NothingNext = "Дальше ничего нет";

    /// <summary>
    /// Hint under the empty «Далее».
    /// </summary>
    public const string NothingNextHint = "Свайп вправо по треку — в конец очереди";

    /// <summary>
    /// Handle of a queue row.
    /// </summary>
    public const string DragHandle = "Перетащить";

    /// <summary>
    /// The playlist name sheet.
    /// </summary>
    public const string NewPlaylistTitle = "Новый плейлист", PlaylistName = "Название", Save = "Сохранить", EnterName = "Введите название";

    /// <summary>
    /// The action of the «Сохранено в …» snackbar.
    /// </summary>
    public const string Open = "Открыть";

    /// <summary>
    /// The chip that resumes following the lyrics.
    /// </summary>
    public const string ReturnToLine = "Вернуться";

    /// <summary>
    /// Share the selected lyrics lines.
    /// </summary>
    public const string Share = "Поделиться";

    /// <summary>
    /// Home sections.
    /// </summary>
    public const string Continue = "Продолжить", RecentlyAdded = "Недавно добавлено", Favorites = "Любимое";

    /// <summary>
    /// Empty home: title.
    /// </summary>
    public const string HomeEmptyTitle = "Здесь появится ваша музыка";

    /// <summary>
    /// Empty home: where the music goes.
    /// </summary>
    public const string HomeEmptyText = "Положите музыку в папку Music/\u2060PocketMusic или добавьте файлы.";

    /// <summary>
    /// Shown for 1 s in the mini player after tracks were added to the queue.
    /// </summary>
    /// <param name="count">
    /// Number of tracks added.
    /// </param>
    /// <returns>
    /// «+1 в очереди», «+12 в очереди».
    /// </returns>
    public static string QueueIncrement(int count) => "+" + count.ToString(Russian) + " в очереди";

    /// <summary>
    /// Name TalkBack reads for a tab.
    /// </summary>
    /// <param name="title">
    /// Tab title.
    /// </param>
    /// <param name="position">
    /// Position, from 1.
    /// </param>
    /// <param name="count">
    /// Number of tabs.
    /// </param>
    /// <returns>
    /// «Поиск, вкладка, 2 из 3».
    /// </returns>
    public static string TabName(string title, int position, int count) =>
        string.Format(Russian, "{0}, {1}, {2} из {3}", title, TabRole, position, count);

    /// <summary>
    /// Name TalkBack reads for the mini player.
    /// </summary>
    /// <param name="title">
    /// Track title.
    /// </param>
    /// <param name="artist">
    /// Artist, if known.
    /// </param>
    /// <param name="playing">
    /// Whether the track plays.
    /// </param>
    /// <returns>
    /// «Сейчас играет: „Karma Police“, Radiohead».
    /// </returns>
    public static string MiniPlayerName(string title, string? artist, bool playing) =>
        NowPlaying + ": „" + title + "“" + (string.IsNullOrWhiteSpace(artist) ? string.Empty : ", " + artist) + (playing ? string.Empty : ", на паузе");

    /// <summary>
    /// The line «Играет из …» of the «Сейчас играет» header.
    /// </summary>
    /// <param name="source">
    /// The source of the queue.
    /// </param>
    /// <returns>
    /// «Играет из альбома „…“», «Играет из плейлиста „…“», «Играет из очереди».
    /// </returns>
    public static string PlayingFrom(QueueSource? source)
    {
        var title = string.IsNullOrWhiteSpace(source?.Title) ? null : "„" + source!.Title + "“";
        return (source?.Type, title) switch
        {
            (PlaybackSurfaces.Album, { } t) => "Играет из альбома " + t,
            (PlaybackSurfaces.Playlist, { } t) => "Играет из плейлиста " + t,
            (PlaybackSurfaces.Artist, { } t) => "Играет из исполнителя " + t,
            (PlaybackSurfaces.Folder, { } t) => "Играет из папки " + t,
            (PlaybackSurfaces.Favorites, _) => "Играет из любимого",
            (_, { } t) => "Играет из " + t,
            _ => "Играет из очереди",
        };
    }

    /// <summary>
    /// The subheading of the source part of «Далее».
    /// </summary>
    /// <param name="source">
    /// The source of the queue.
    /// </param>
    /// <returns>
    /// «Из альбома „…“», «Из плейлиста „…“».
    /// </returns>
    public static string FromSource(QueueSource? source)
    {
        var title = string.IsNullOrWhiteSpace(source?.Title) ? null : "„" + source!.Title + "“";
        return (source?.Type, title) switch
        {
            (PlaybackSurfaces.Album, { } t) => "Из альбома " + t,
            (PlaybackSurfaces.Playlist, { } t) => "Из плейлиста " + t,
            (PlaybackSurfaces.Artist, { } t) => "Из исполнителя " + t,
            (PlaybackSurfaces.Folder, { } t) => "Из папки " + t,
            (PlaybackSurfaces.Favorites, _) => "Из любимого",
            (_, { } t) => "Из " + t,
            _ => "Из источника",
        };
    }

    /// <summary>
    /// The total line of the queue.
    /// </summary>
    /// <param name="count">
    /// Tracks in the current track and «Далее».
    /// </param>
    /// <param name="duration">
    /// Their total duration.
    /// </param>
    /// <returns>
    /// «18 треков · 1 ч 12 мин».
    /// </returns>
    public static string QueueTotal(int count, TimeSpan duration) => RuPlural.Track.Count(count) + " · " + RuDuration.Total(duration);

    /// <summary>
    /// The position TalkBack announces after «Выше» or «Ниже».
    /// </summary>
    /// <param name="position">
    /// New position in «Далее», from 1.
    /// </param>
    /// <param name="count">
    /// Tracks in «Далее».
    /// </param>
    /// <returns>
    /// «Позиция 2 из 7».
    /// </returns>
    public static string QueuePosition(int position, int count) => string.Format(Russian, "Позиция {0} из {1}", position, count);

    /// <summary>
    /// The snackbar after «Сохранить как плейлист».
    /// </summary>
    /// <param name="name">
    /// Playlist name.
    /// </param>
    /// <returns>
    /// «Сохранено в „Дорога“».
    /// </returns>
    public static string SavedTo(string name) => "Сохранено в „" + name + "“";

    /// <summary>
    /// Card «Любимое · N треков».
    /// </summary>
    /// <param name="count">
    /// Favorite tracks.
    /// </param>
    /// <returns>
    /// «Любимое · 124 трека».
    /// </returns>
    public static string FavoritesCard(int count) => Favorites + " · " + RuPlural.Track.Count(count);

    /// <summary>
    /// Name TalkBack reads for the output button.
    /// </summary>
    /// <param name="output">
    /// Current route.
    /// </param>
    /// <returns>
    /// «Вывод звука: Bluetooth».
    /// </returns>
    public static string OutputName(OutputDevice output) => Output + ": " + output.Kind switch
    {
        OutputKind.Bluetooth => "Bluetooth",
        OutputKind.Wired => "наушники",
        OutputKind.Speaker => "динамик",
        _ => string.IsNullOrWhiteSpace(output.Name) ? "другое устройство" : output.Name,
    };

    /// <summary>
    /// The line «Громкость» of «О треке».
    /// </summary>
    /// <param name="info">
    /// What the player applies.
    /// </param>
    /// <returns>
    /// «По альбому, применено −7,2 дБ», «Нет данных — без усиления», «Выравнивание громкости недоступно».
    /// </returns>
    public static string Loudness(LoudnessInfo info) => info.Basis switch
    {
        LoudnessBasis.NoData => LoudnessNoData,
        LoudnessBasis.Unavailable => LoudnessUnavailable,
        LoudnessBasis.Off => "Выключено",
        LoudnessBasis.Album => "По альбому, " + PlaybackTexts.AppliedGain(info),
        _ => "По треку, " + PlaybackTexts.AppliedGain(info),
    };

    /// <summary>
    /// Where a file came from.
    /// </summary>
    /// <param name="provenance">
    /// Provenance source.
    /// </param>
    /// <returns>
    /// A phrase for «О треке».
    /// </returns>
    public static string Provenance(string? provenance) => provenance switch
    {
        "share" => "Получен через «Поделиться»",
        "picker" => "Добавлен из файлов",
        "folder_move" => "Перенесён из папки телефона",
        "folder_copy" => "Скопирован из папки телефона",
        "inbox" => "Из папки Inbox",
        "download" => "Скачан",
        _ => "Найден в коллекции",
    };

    /// <summary>
    /// A decibel value with the typographic minus.
    /// </summary>
    /// <param name="db">
    /// Gain in dB.
    /// </param>
    /// <returns>
    /// «−7,2 дБ».
    /// </returns>
    public static string Decibels(double db) => Math.Round(db, 1, MidpointRounding.AwayFromZero).ToString("+0.0;-0.0;0.0", Russian).Replace('-', '−') + " дБ";

    /// <summary>
    /// Channel count in words.
    /// </summary>
    /// <param name="channels">
    /// Number of channels.
    /// </param>
    /// <returns>
    /// «стерео», «моно» or «6 каналов».
    /// </returns>
    public static string Channels(int channels) => channels switch
    {
        1 => "моно",
        2 => "стерео",
        _ => channels.ToString(Russian) + " " + new RuPlural("канал", "канала", "каналов").Form(channels),
    };
}
