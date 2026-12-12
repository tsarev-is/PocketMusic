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
    /// Opens the full player from the mini player.
    /// </summary>
    public const string Expand = "Развернуть";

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
    public const string LoudnessNoData = "Нет данных, усиление не применяется";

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
    public const string NothingNextHint = "Свайп вправо добавляет трек в конец очереди";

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
    /// The sections of the sheet «О треке», in their order, and the captions inside «Звук».
    /// </summary>
    public const string SoundSection = "Звук", ProvenanceSection = "Происхождение и проверка", CreditsSection = "Кредиты",
        PlaylistsSection = "В плейлистах";

    /// <summary>
    /// «Происхождение и проверка»: the labels of the lines and the texts of a file without a known source or a check.
    /// </summary>
    public const string SourceLabel = "Источник", SourceLinkLabel = "Ссылка", SourceIdLabel = "Идентификатор", ReceivedLabel = "Получен",
        OriginalFormatLabel = "Исходный формат", VerificationLabel = "Проверка", NotVerified = "Проверка ещё не выполнена",
        AcoustIdVerified = "Проверено AcoustID", AcoustIdMismatch = "AcoustID не подтвердил запись", FullBand = "Полоса частот полная";

    /// <summary>
    /// «Кредиты»: the four groups, the states without credits and their actions.
    /// </summary>
    public const string CreditsWriters = "Авторы музыки и слов", CreditsPerformers = "Исполнители", CreditsProducers = "Продюсеры",
        CreditsEngineers = "Звукорежиссёры", CreditsNotLoaded = "Кредиты ещё не загружены", LoadCredits = "Загрузить кредиты",
        CreditsNotMatched = "Кредитов нет: трек не сопоставлен с MusicBrainz", CreditsEmpty = "Кредитов в MusicBrainz нет",
        CreditsUnavailable = "MusicBrainz недоступен. Попробуйте позже", CreditsRetry = "Повторить",
        CreditsDisabled = "MusicBrainz выключен в настройках", CreditsEnable = "Включить", CreditsLoading = "Загружаем кредиты";

    /// <summary>
    /// «В плейлистах» of a track that is in none, and the actions under the sections of the sheet.
    /// </summary>
    public const string NotInPlaylists = "Нет в плейлистах", FindBetterCopy = "Найти копию лучше", EditTags = "Изменить теги", CompleteAlbum = "Дополнить альбом",
        ActionNotAvailable = "Недоступно в этой версии";

    /// <summary>
    /// The source of a file the scanner found in the collection folder: «Источник неизвестен · найден в папке коллекции 12 марта 2026».
    /// </summary>
    /// <param name="found">
    /// The date the file was found.
    /// </param>
    /// <returns>
    /// The phrase.
    /// </returns>
    public static string UnknownSource(string found) => "Источник неизвестен · найден в папке коллекции " + found;

    /// <summary>
    /// The mark of a file whose spectrum ends early: «Срез на 16 кГц. Возможно, из 128 кбит/с».
    /// </summary>
    /// <param name="bandLimitHz">
    /// The highest frequency of the file.
    /// </param>
    /// <returns>
    /// The mark, or <see langword="null"/> for a file with the full band.
    /// </returns>
    public static string? BandLimit(int bandLimitHz)
    {
        var bitrate = bandLimitHz switch
        {
            <= 11_500 => 64,
            <= 16_500 => 128,
            <= 19_200 => 192,
            _ => 0,
        };
        return bitrate == 0 ? null : $"Срез на {Math.Round(bandLimitHz / 1000.0).ToString(Russian)} кГц. Возможно, из {bitrate.ToString(Russian)} кбит/с";
    }

    /// <summary>
    /// What a credited person did, in the words of the interface: «музыка», «слова», «сведение», an instrument or the kind of vocals.
    /// </summary>
    /// <param name="role">
    /// The relationship type of MusicBrainz.
    /// </param>
    /// <param name="attributes">
    /// The instruments or the kind of vocals, as MusicBrainz names them.
    /// </param>
    /// <returns>
    /// The detail after the name, or <see langword="null"/> when the group says it all.
    /// </returns>
    public static string? CreditDetail(string role, IReadOnlyList<string> attributes)
    {
        var parts = attributes.Select(Instrument).ToList();
        return role switch
        {
            "composer" => "музыка",
            "lyricist" => "слова",
            "writer" => "музыка и слова",
            "vocal" => parts.Count > 0 ? string.Join(", ", parts) : "вокал",
            "instrument" => parts.Count > 0 ? string.Join(", ", parts) : null,
            "mix" => "сведение",
            "mastering" => "мастеринг",
            "recording" => "запись",
            _ => null,
        };
    }

    // The instruments and voices MusicBrainz names most often; any other keeps the name MusicBrainz gave it.
    private static string Instrument(string name) => name.ToLowerInvariant() switch
    {
        "vocals" or "lead vocals" => "вокал",
        "background vocals" or "backing vocals" => "бэк-вокал",
        "guitar" => "гитара",
        "electric guitar" => "электрогитара",
        "acoustic guitar" => "акустическая гитара",
        "bass" or "bass guitar" or "electric bass guitar" => "бас-гитара",
        "drums" or "drums (drum set)" or "drum set" => "ударные",
        "percussion" => "перкуссия",
        "piano" => "фортепиано",
        "keyboard" or "keyboards" => "клавишные",
        "synthesizer" => "синтезатор",
        "violin" => "скрипка",
        "cello" => "виолончель",
        "saxophone" => "саксофон",
        "trumpet" => "труба",
        "flute" => "флейта",
        "accordion" => "аккордеон",
        "harmonica" => "губная гармоника",
        _ => name,
    };

    /// <summary>
    /// The lyrics screen without lyrics: the states and their actions.
    /// </summary>
    public const string LyricsNone = "Текста нет", FindLyrics = "Найти текст", LyricsInstrumental = "Инструментальный трек",
        LyricsNotFound = "Текст не найден в LRCLIB", LyricsOfflineTitle = "Нет сети",
        LyricsOfflineText = "Текст можно будет найти, когда появится подключение", LyricsUnavailableTitle = "LRCLIB недоступен",
        LyricsUnavailableText = "Попробуйте позже", LyricsDisabled = "Поиск текстов выключен в настройках", LyricsEnable = "Включить",
        LyricsRetry = "Повторить", LyricsSearching = "Ищем текст";

    /// <summary>
    /// The lyrics screen: the menu item that starts the selection, the hint at the sixth line, the TalkBack action of a timed line.
    /// </summary>
    public const string SelectLines = "Выбрать строки", SelectionLimit = "Можно выбрать до 5 строк", SeekToLine = "Перемотать к строке",
        PlayFromLine = "Играть с этой строки", CancelSelection = "Отменить выбор", LyricsMenu = "Меню текста",
        SelectLinesPrompt = "Коснитесь нужных строк";

    /// <summary>
    /// The selection bar of the lyrics screen: «Выбрано 3».
    /// </summary>
    /// <param name="count">
    /// How many lines are selected.
    /// </param>
    /// <returns>
    /// The label.
    /// </returns>
    public static string SelectedLines(int count) => "Выбрано " + count.ToString(System.Globalization.CultureInfo.GetCultureInfo("ru-RU"));

    /// <summary>
    /// What TalkBack reads for the heading of the lyrics screen: «Текст: Группа крови».
    /// </summary>
    /// <param name="title">
    /// The title of the track.
    /// </param>
    /// <returns>
    /// The phrase.
    /// </returns>
    public static string LyricsOf(string title) => string.IsNullOrWhiteSpace(title) ? Lyrics : Lyrics + ": " + title;

    /// <summary>
    /// The text «Поделиться» sends: the selected lines, then the artist and the title.
    /// </summary>
    /// <param name="lines">
    /// The selected lines.
    /// </param>
    /// <param name="artist">
    /// The artist.
    /// </param>
    /// <param name="title">
    /// The title of the track.
    /// </param>
    /// <returns>
    /// The text.
    /// </returns>
    public static string SharedLyrics(IEnumerable<string> lines, string artist, string title)
    {
        var text = string.Join('\n', lines);
        var credit = string.Join(" · ", new[] { artist, title }.Where(part => !string.IsNullOrWhiteSpace(part)));
        return credit.Length == 0 ? text : text + "\n\n" + credit;
    }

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
        if (EditionTexts.Source(source) is { } generated)
            return "Играет из" + generated;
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
        if (EditionTexts.Source(source) is { } generated)
            return "Из" + generated;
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
        OutputKind.Car => "машина",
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
    /// «По альбому, применено −7,2 дБ», «Нет данных, усиление не применяется», «Выравнивание громкости недоступно».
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
