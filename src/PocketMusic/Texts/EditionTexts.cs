using System.Globalization;
using PocketMusic.Core.Acquisition;
using PocketMusic.Core.Playback;
using PocketMusic.Core.Recommendations;
using PocketMusic.Core.Recommendations.Editions;
using PocketMusic.Core.Recommendations.Endless;
using PocketMusic.Core.Recommendations.Facets;

namespace PocketMusic.Texts;

/// <summary>
/// The texts of the generated lists, the radio, the smart shuffle and «Автопродолжение».
/// </summary>
public static class EditionTexts
{
    private static readonly CultureInfo Russian = CultureInfo.GetCultureInfo("ru-RU");

    /// <summary>
    /// The list of the generated lists and the page of an edition.
    /// </summary>
    internal const string Title = "Подборки",
        Subtitle = "Моё радио, миксы, радар и открытия",
        Mixes = "Миксы",
        Play = "Играть",
        Shuffle = "Перемешать",
        Save = "Сохранить как плейлист",
        Saved = "Сохранено",
        Open = "Открыть",
        Previous = "Прошлый выпуск",
        Delayed = "Обновление задержалось",
        ColdStart = "Подборки станут точнее через несколько дней",
        FirstBySound = "Миксы теперь собираются по звучанию",
        FindCopy = "Найти копию",
        Loading = "Загрузка",
        Failed = "Не удалось. Попробуйте ещё раз",
        NothingToPlay = "В этом выпуске нет треков, которые можно сыграть";

    /// <summary>
    /// Releases and artists outside the collection.
    /// </summary>
    internal const string Shelf = "Можно скачать",
        ShelfWaiting = "Ищем кандидатов, нужен Wi-Fi",
        ShelfOff = "Поиск кандидатов выключен в настройках приватности",
        ShelfEmpty = "На этой неделе новых кандидатов не нашлось",
        Download = "Скачать",
        DownloadRelease = "Скачать релиз",
        Discography = "Дискография",
        Preview = "Послушать фрагмент",
        PreviewPending = "Ищем фрагмент",
        PreviewMissing = "Фрагмент не найден",
        Wish = "В желаемое",
        Wished = "В желаемом",
        Refuse = "Не интересно",
        Refused = "Скрыто",
        Queued = "В очереди",
        DownloadStarted = "Добавлено в загрузки",
        SearchingSource = "Ищем источник",
        NoSource = "Источник не найден",
        NoSpace = "Мало места",
        AlreadyOwned = "Уже в коллекции",
        NotInCollection = "Нет в коллекции";

    /// <summary>
    /// Radio and smart shuffle.
    /// </summary>
    internal const string MyRadio = "Моё радио",
        MyRadioHint = "Вся коллекция по вашему вкусу",
        Radio = "Радио",
        TrackRadio = "Радио по треку",
        SmartShuffle = "Умное перемешивание",
        NothingSimilar = "Похожего в коллекции пока нет",
        NothingSimilarAnywhere = "Похожего пока нет",
        RadioEnded = "Похожие треки закончились",
        AllRested = "Всё подходящее звучало в последние часы",
        NothingToOffer = "В коллекции пока нечего предложить",
        NothingInMood = "Подходящих треков сейчас нет",
        Inserted = "Подобрано приложением";

    /// <summary>
    /// «Автопродолжение» in the queue and in the settings.
    /// </summary>
    internal const string Autoplay = "Автопродолжение",
        AutoplayHint = "Похожие треки из коллекции после конца очереди",
        AutoplayDefault = "Автопродолжение по умолчанию",
        AutoplayDefaultHint = "Новая очередь продолжится похожими треками из коллекции";

    /// <summary>
    /// The operation in «Приватность» and in the journal of what the app sent.
    /// </summary>
    internal const string Candidates = "Кандидаты „Открытий“",
        CandidatesHint = "Ночью по Wi-Fi приложение ищет исполнителей, которых нет в коллекции: раз в неделю в YouTube Music, Bandcamp и SoundCloud, " +
            "а для радио и миксов каждую ночь в YouTube Music, до 100 поисков. Раз в неделю оно ищет и новинки ваших главных стилей в Bandcamp. Если установлен анализ звучания, загружает до 100 фрагментов найденного и сравнивает их на телефоне. " +
            "Уходят только имена этих исполнителей, названия стилей и запросы фрагментов";

    /// <summary>
    /// What stands in the place of the two lists of the sound on «Главная» before they come out.
    /// </summary>
    internal const string MoodHint = "Появится после недели прослушиваний с анализом звучания",
        RightNowHint = "Появится, когда накопится история в это время суток";

    /// <summary>
    /// The name of what a state stands for.
    /// </summary>
    /// <param name="state">
    /// The state of a list.
    /// </param>
    /// <returns>
    /// «Микс 2», or «Миксы» when there is none.
    /// </returns>
    public static string Name(EditionState state) => state.List == EditionCatalog.Mix && state.Slot == 0 ? Mixes : state.Title;

    /// <summary>
    /// When the next edition comes.
    /// </summary>
    /// <param name="next">
    /// Its day.
    /// </param>
    /// <param name="today">
    /// Today.
    /// </param>
    /// <returns>
    /// «Обновится завтра», «Обновится в понедельник», «Обновится 18 декабря».
    /// </returns>
    public static string Next(DateOnly next, DateOnly today) => (next.DayNumber - today.DayNumber) switch
    {
        <= 0 => "Обновится сегодня",
        1 => "Обновится завтра",
        <= 6 => "Обновится " + next.DayOfWeek switch
        {
            DayOfWeek.Monday => "в понедельник",
            DayOfWeek.Tuesday => "во вторник",
            DayOfWeek.Wednesday => "в среду",
            DayOfWeek.Thursday => "в четверг",
            DayOfWeek.Friday => "в пятницу",
            DayOfWeek.Saturday => "в субботу",
            _ => "в воскресенье",
        },
        _ => "Обновится " + Day(next, today),
    };

    /// <summary>
    /// When the next edition of a list comes, with the hour for a list that comes out several times a day.
    /// </summary>
    /// <param name="state">
    /// The state of the list.
    /// </param>
    /// <param name="today">
    /// Today.
    /// </param>
    /// <returns>
    /// «Обновится в 12:00», «Обновится в понедельник».
    /// </returns>
    public static string Next(EditionState state, DateOnly today) => state.NextHour is { } hour ? "Обновится в " + Hour(hour) : Next(state.Next, today);

    /// <summary>
    /// An hour on the clock.
    /// </summary>
    /// <param name="hour">
    /// From 0 to 23.
    /// </param>
    /// <returns>
    /// «08:00».
    /// </returns>
    public static string Hour(int hour) => new TimeOnly(hour, 0).ToString("HH:mm", CultureInfo.InvariantCulture);

    /// <summary>
    /// The day of an edition.
    /// </summary>
    /// <param name="day">
    /// The day.
    /// </param>
    /// <param name="today">
    /// Today.
    /// </param>
    /// <returns>
    /// «11 декабря», with the year when it is another one.
    /// </returns>
    public static string Day(DateOnly day, DateOnly today) => day.ToString(day.Year == today.Year ? "d MMMM" : "d MMMM yyyy", Russian);

    /// <summary>
    /// The name of a playlist made of an edition.
    /// </summary>
    /// <param name="edition">
    /// The edition.
    /// </param>
    /// <returns>
    /// «Радар релизов · 11 дек.».
    /// </returns>
    public static string PlaylistName(Edition edition)
    {
        var day = edition.Day.ToString("d MMM", Russian);
        return edition.Title + " · " + (day.EndsWith('.') || edition.Day.Month == 5 ? day : day + ".") + (edition.Hour is { } hour ? ", " + Hour(hour) : string.Empty);
    }

    /// <summary>
    /// Why a list has no edition.
    /// </summary>
    /// <param name="hint">
    /// The reason.
    /// </param>
    /// <returns>
    /// The title and the explanation.
    /// </returns>
    public static (string Title, string Text) Hint(EditionHint hint) => hint switch
    {
        EditionHint.EverythingHeard => ("Всё в коллекции уже прослушано", "Можно скачать новое"),
        EditionHint.OfferedRecently => ("Новое уже было в недавних выпусках", "Треки, которые вы не включали, вернутся через четыре недели. Можно скачать новое"),
        EditionHint.NothingNew => ("Нового выпуска нет", "В прошлом было всё подходящее. Следующий появится, когда накопится новое"),
        EditionHint.ShortHistory => ("Пока рано", "Появится, когда накопится история за несколько месяцев"),
        EditionHint.NothingForgotten => ("Забытых треков нет", "Всё, что вы часто слушали, звучало недавно"),
        EditionHint.NoListens => ("Пока пусто", "Послушайте немного, и здесь появятся треки"),
        EditionHint.NoReleases => ("Новинок нет", "Подпишитесь на исполнителей, чтобы видеть их новинки"),
        EditionHint.SmallCollection => ("Миксов пока нет", "Для микса нужно хотя бы 30 треков похожих исполнителей"),
        EditionHint.NoSoundOfWeek => ("Пока рано", MoodHint),
        EditionHint.QuietSlot => ("Пока рано", RightNowHint),
        _ => ("Выпуск ещё собирается", "Он появится здесь сам"),
    };

    /// <summary>
    /// One line about a list on the page «Подборки».
    /// </summary>
    /// <param name="state">
    /// The state of the list.
    /// </param>
    /// <param name="today">
    /// Today.
    /// </param>
    /// <returns>
    /// The style and artists of a mix, the hint, or when it is updated.
    /// </returns>
    public static string Line(EditionState state, DateOnly today)
    {
        if (state.IssueId is null)
        {
            return Hint(state.Hint ?? EditionHint.NotReady).Text;
        }

        var update = state.Delayed ? Delayed : Next(state, today);
        return string.Join("\n", new[] { state.Subtitle, update, state.FirstBySound ? FirstBySound : null, state.ColdStart ? ColdStart : null }.Where(line => !string.IsNullOrEmpty(line)));
    }

    /// <summary>
    /// What happens with a release that is downloaded.
    /// </summary>
    /// <param name="offer">
    /// The release.
    /// </param>
    /// <param name="job">
    /// Its download.
    /// </param>
    /// <returns>
    /// The text, or <see langword="null"/> when nothing happens and it can be downloaded.
    /// </returns>
    public static string? Status(ReleaseOffer offer, DownloadJob? job) => offer.Status switch
    {
        OfferStatus.Dismissed => Refused,
        _ when offer.OwnedTrackId is not null => AlreadyOwned,
        OfferStatus.Saved => Wished,
        OfferStatus.Queued => job switch
        {
            null => Queued,
            { State: DownloadState.Imported } => "Скачано",
            { State: DownloadState.Cancelled or DownloadState.Failed } => null,
            { State: DownloadState.Paused } => "На паузе",
            { State: DownloadState.WaitingForNetwork } => "Ждёт сеть",
            { State: DownloadState.WaitingForUser, Reason: DownloadReason.LowSpace } => NoSpace,
            { State: DownloadState.WaitingForUser } => "Ждёт действия",
            { State: DownloadState.Downloading, BytesTotal: > 0 } => "Скачивается " + DownloadTexts.Percent(job.BytesDone, job.BytesTotal),
            { State: DownloadState.Downloading } => "Скачивается",
            _ => Queued,
        },
        _ => null,
    };

    /// <summary>
    /// Why a radio does not start.
    /// </summary>
    /// <param name="outcome">
    /// The outcome.
    /// </param>
    /// <param name="seed">
    /// What it would start from.
    /// </param>
    /// <returns>
    /// The text.
    /// </returns>
    public static string NoRadio(RecommendationOutcome outcome, RadioSeed seed) => outcome switch
    {
        RecommendationOutcome.AllOnCooldown => AllRested,
        _ when seed.Mood is not null => NothingInMood,
        _ when seed.Kind == RadioSeedKind.Taste => NothingToOffer,
        RecommendationOutcome.SimilarOnlyInNetwork => NothingSimilar,
        _ => NothingSimilarAnywhere,
    };

    /// <summary>
    /// The name of a radio in «Играет из».
    /// </summary>
    /// <param name="name">
    /// The track, the artist or the list.
    /// </param>
    /// <returns>
    /// «Радио · X».
    /// </returns>
    public static string RadioOf(string name) => Radio + " · " + name;

    /// <summary>
    /// The name of «Моё радио» with a mood.
    /// </summary>
    /// <param name="mood">
    /// The mood.
    /// </param>
    /// <returns>
    /// «Моё радио · Спокойное».
    /// </returns>
    public static string MoodRadio(RadioMood mood) => MyRadio + " · " + RecommendationTexts.Mood(mood);

    /// <summary>
    /// The source of a queue the app fills.
    /// </summary>
    /// <param name="source">
    /// The source.
    /// </param>
    /// <returns>
    /// «Моё радио», «подборки „Микс 2“», or <see langword="null"/> for a source of the owner.
    /// </returns>
    internal static string? Source(QueueSource? source) => source switch
    {
        { Type: RecommendationSurfaces.MyRadio } => ": " + (RadioSeed.Of(source)?.Mood is { } mood ? MoodRadio(mood) : MyRadio),
        { Type: RecommendationSurfaces.Radio, Title: { Length: > 0 } title } => ": " + title,
        { Type: { } type, Title: { Length: > 0 } title } when EditionCatalog.Find(type) is not null => " подборки „" + title + "“",
        _ => null,
    };
}
