using PocketMusic.Core.Recommendations.Control;
using PocketMusic.Core.Recommendations.Explanations;
using PocketMusic.Core.Recommendations.Facets;
using PocketMusic.Core.Recommendations.Graph;
using PocketMusic.Core.Recommendations.Signals;

namespace PocketMusic.Texts;

/// <summary>
/// The texts of the recommendations: the reasons, the reactions, the session that is not counted and the settings.
/// </summary>
public static class RecommendationTexts
{
    /// <summary>
    /// The sheet «Почему этот трек» and the reactions.
    /// </summary>
    internal const string Why = "Почему?",
        WhyTitle = "Почему этот трек",
        MoreLike = "Больше такого",
        LessLike = "Меньше такого",
        NotNow = "Не сейчас",
        Never = "Никогда",
        NeverPlay = "Не играть никогда",
        NeverTrack = "Не играть никогда этот трек",
        Noted = "Учтём",
        TrackExcluded = "Трек исключён",
        ArtistExcluded = "Исполнитель исключён",
        StyleExcluded = "Стиль исключён",
        Failed = "Не удалось сохранить. Попробуйте ещё раз",
        OpenTrack = "Открыть трек";

    /// <summary>
    /// The chips of the moods and the filter of the voice.
    /// </summary>
    internal const string Moods = "Настроение радио",
        Voice = "Вокал",
        UnknownVoiceHint = "Треки, звучание которых ещё не проанализировано, остаются";

    /// <summary>
    /// The session that is not counted and the playlist that is not counted.
    /// </summary>
    internal const string ExcludeSession = "Не учитывать эту сессию",
        SessionExcluded = "Сессия не учитывается",
        NotCounted = "Не учитывалось",
        On = "включено",
        ExcludePlaylist = "Не учитывать в рекомендациях",
        ExcludePlaylistHint = "Прослушивания и порядок треков не влияют на ваш вкус",
        PlaylistExcluded = "Плейлист не учитывается в рекомендациях",
        PlaylistCounted = "Плейлист снова учитывается в рекомендациях";

    /// <summary>
    /// Similar artists on the page of an artist.
    /// </summary>
    internal const string SimilarArtists = "Похожие исполнители",
        InCollection = "В коллекции";

    /// <summary>
    /// The settings section and its sheets.
    /// </summary>
    internal const string Title = "Рекомендации",
        NoveltyTitle = "Знакомое и новое",
        NoveltyHint = "Для того, что приложение выбирает само",
        Less = "Меньше нового",
        More = "Больше нового",
        Versions = "Не предлагать версии",
        Languages = "Языки",
        AllLanguages = "Все",
        NothingExcluded = "Предлагать все",
        Years = "Годы выпуска",
        AnyYears = "Любые",
        YearFrom = "С года",
        YearTo = "По год",
        YearsInvalid = "Укажите годы четырьмя цифрами, первый не позже второго",
        UnknownLanguageHint = "Треки, язык которых не понять по названию, остаются",
        UnknownYearHint = "Треки без года остаются",
        NeverEmpty = "Пока пусто",
        NeverEmptyHint = "Здесь будут исполнители, треки и стили, которые вы исключили",
        Return = "Вернуть",
        Returned = "Возвращено",
        Reset = "Сбросить профиль",
        ResetQuestion = "Сбросить профиль?",
        ResetText = "Приложение забудет, что вам нравится. История, любимое, плейлисты и список «Не играть никогда» останутся.",
        ResetDone = "Профиль сброшен",
        Cancel = "Отмена",
        Save = "Сохранить";

    /// <summary>
    /// The value of the slider.
    /// </summary>
    /// <param name="percent">
    /// The share of the new.
    /// </param>
    /// <returns>
    /// «Знакомое 70 %, новое 30 %».
    /// </returns>
    public static string Novelty(int percent) => $"Знакомое\u00a0{100 - percent}\u00a0%, новое\u00a0{percent}\u00a0%";

    /// <summary>
    /// The name of a mood.
    /// </summary>
    /// <param name="mood">
    /// The mood.
    /// </param>
    /// <returns>
    /// The label of its chip.
    /// </returns>
    public static string Mood(RadioMood mood) => mood switch
    {
        RadioMood.Calm => "Спокойное",
        RadioMood.Energetic => "Энергичное",
        RadioMood.Sad => "Грустное",
        RadioMood.Dance => "Танцевальное",
        RadioMood.Focus => "Для работы",
        _ => "Бег",
    };

    /// <summary>
    /// What the screen reader says on a chip of a mood.
    /// </summary>
    /// <param name="mood">
    /// The mood.
    /// </param>
    /// <param name="selected">
    /// Whether the radio plays it.
    /// </param>
    /// <returns>
    /// «Спокойное, настроение радио, выбрано».
    /// </returns>
    public static string MoodName(RadioMood mood, bool selected) => Mood(mood) + ", настроение радио, " + (selected ? "выбрано" : "не выбрано");

    /// <summary>
    /// A choice of the filter «Вокал».
    /// </summary>
    /// <param name="voice">
    /// The choice.
    /// </param>
    /// <returns>
    /// The label.
    /// </returns>
    public static string VoiceName(VoiceFilter voice) => voice switch
    {
        VoiceFilter.Vocal => "Только с вокалом",
        VoiceFilter.Instrumental => "Только инструментал",
        _ => "Любые",
    };

    /// <summary>
    /// The reason in one sentence.
    /// </summary>
    /// <param name="reason">
    /// The saved reason.
    /// </param>
    /// <returns>
    /// The text.
    /// </returns>
    public static string Reason(Explanation reason) => (reason.Kind, reason.Subject) switch
    {
        (ExplanationKind.SimilarTo, { } subject) => $"Похоже на {subject}",
        (ExplanationKind.ListenersAlsoPlay, { } subject) => $"Слушатели {subject} часто слушают и {reason.Artist ?? "этого исполнителя"} (ListenBrainz)",
        (ExplanationKind.MemberOf, { } subject) => $"Участник группы {subject}",
        (ExplanationKind.GroupWith, { } subject) => $"Группа, в которой играет {subject}",
        (ExplanationKind.WorkedWith, { } subject) => $"Есть совместные записи с {subject}",
        (ExplanationKind.Producer, { } subject) => $"Общая работа над записями: {subject}",
        (ExplanationKind.SameLabel, { } subject) => $"Тот же лейбл, что у {subject}",
        (ExplanationKind.OwnNeighbour, { } subject) => $"Часто стоит рядом с {subject} в ваших плейлистах и сессиях",
        (ExplanationKind.FavoriteTrack, _) => "Вам нравится этот трек",
        (ExplanationKind.FavoriteArtist, { } subject) => $"Вы часто слушаете {subject}",
        (ExplanationKind.NewRelease, _) => "Новый релиз исполнителя, на которого вы подписаны",
        (ExplanationKind.OwnCollection, _) => "Из вашей коллекции",
        (ExplanationKind.OnRepeat, _) => "Вы часто слушали его в последний месяц",
        (ExplanationKind.LongSilent, _) => "Раньше вы часто его слушали, но давно не включали",
        (ExplanationKind.AddedLately, _) => "Добавлено в коллекцию на этой неделе",
        (ExplanationKind.NewByFavorite, { } subject) => $"Новый релиз: {subject}, вы часто слушаете этого исполнителя",
        (ExplanationKind.NewBySimilar, { } subject) => $"Новый релиз исполнителя, близкого к {subject}",
        (ExplanationKind.NewInStyle, _) => "Новинка в стиле, который вы слушаете",
        (ExplanationKind.InCollection, { } subject) => $"В вашей коллекции много треков {subject} или они добавлены недавно",
        (ExplanationKind.InCollection, _) => "Из вашей коллекции",
        (ExplanationKind.RecapTop, _) => RecapTexts.Top(reason.Detail),
        (ExplanationKind.SimilarSound, { } subject) => $"Похоже по звучанию на „{subject}“" + (reason.Detail is { } artist ? ", " + artist : string.Empty),
        (ExplanationKind.SimilarSound, _) => "Похоже по звучанию на то, что вы слушаете",
        (ExplanationKind.MoodOfWeek, _) => "Подходит к настроению вашей недели",
        (ExplanationKind.UsualNow, { } subject) => $"В это время вы часто слушаете {subject}",
        (ExplanationKind.UsualNow, _) => "Похоже на то, что вы слушаете в это время",
        (ExplanationKind.SoundsLike, { } subject) when reason.TrackId is not null => $"Похоже по звучанию на „{subject}“" + (reason.Detail is { } by ? ", " + by : string.Empty),
        (ExplanationKind.SoundsLike, { } subject) => $"Похоже по звучанию на {subject}",
        (ExplanationKind.TasteFacet, { } label) => $"Ваш вкус: {label}",
        _ => "Пробуем новое",
    };

    /// <summary>
    /// The evidence under the reason.
    /// </summary>
    /// <param name="reason">
    /// The saved reason.
    /// </param>
    /// <returns>
    /// The text, or <see langword="null"/> when the reason says everything.
    /// </returns>
    public static string? Evidence(Explanation reason) => reason.Kind switch
    {
        ExplanationKind.SimilarTo when reason.Detail is { } style => $"Общий стиль: {style}",
        ExplanationKind.SameLabel when reason.Detail is { } label => $"Лейбл: {label}",
        ExplanationKind.MemberOf or ExplanationKind.GroupWith or ExplanationKind.WorkedWith => "По данным MusicBrainz",
        ExplanationKind.Producer => "Продюсер, по данным MusicBrainz",
        ExplanationKind.FavoriteTrack => "По вашим прослушиваниям и отметкам",
        ExplanationKind.NewRelease => reason.Subject,
        ExplanationKind.Exploring => "Этого исполнителя вы почти не слушали",
        ExplanationKind.OwnCollection => "Отдельной причины выбрать именно его нет",
        ExplanationKind.OnRepeat when Times(reason.Detail) is { } times => $"Прослушиваний за 30 дней: {times}",
        ExplanationKind.LongSilent when Times(reason.Detail) is { } times => $"Прослушиваний: {times}, последнее больше двух месяцев назад",
        ExplanationKind.AddedLately => reason.Subject,
        ExplanationKind.NewByFavorite or ExplanationKind.NewBySimilar => "По данным ListenBrainz",
        ExplanationKind.NewInStyle when reason.Detail is { } style => $"Стиль: {style}",
        ExplanationKind.SimilarSound or ExplanationKind.MoodOfWeek => "По анализу звучания на телефоне",
        ExplanationKind.UsualNow => "По вашим прослушиваниям в эти часы за восемь недель",
        ExplanationKind.TasteFacet => "Звучит как то, что вы часто слушаете",
        ExplanationKind.InCollection => "Пока прослушиваний мало, подборки собираются по составу коллекции",
        _ => null,
    };

    private static string? Times(string? detail) =>
        long.TryParse(detail, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var count) ? Core.Text.RuNumber.Format(count) : null;

    /// <summary>
    /// Why an artist stands among the similar ones of another.
    /// </summary>
    /// <param name="artist">
    /// The similar artist.
    /// </param>
    /// <param name="self">
    /// The artist of the page.
    /// </param>
    /// <returns>
    /// The text.
    /// </returns>
    public static string Similar(SimilarArtist artist, string self) => artist.Kind switch
    {
        ArtistEdgeKind.Similar => $"Слушатели {self} часто слушают и {artist.Name}",
        ArtistEdgeKind.Member => artist.Forward ? $"Участник группы {self}" : $"Группа, в которой играет {self}",
        ArtistEdgeKind.Collaboration => "Есть совместные записи",
        ArtistEdgeKind.Producer => artist.Forward ? $"Продюсер записей {self}" : $"{self} продюсирует записи",
        ArtistEdgeKind.Label => "Тот же лейбл",
        _ => "Часто рядом в ваших плейлистах и сессиях",
    };

    /// <summary>
    /// The menu item that excludes a target.
    /// </summary>
    /// <param name="target">
    /// The target.
    /// </param>
    /// <returns>
    /// The label.
    /// </returns>
    public static string NeverLabel(NeverTarget target) => target.Type switch
    {
        FeedbackTargetType.Artist => $"Не играть никогда исполнителя {target.Name}",
        FeedbackTargetType.Style => $"Не играть никогда стиль {target.Name}",
        _ => NeverTrack,
    };

    /// <summary>
    /// What an excluded thing is.
    /// </summary>
    /// <param name="target">
    /// The target.
    /// </param>
    /// <returns>
    /// «Исполнитель», «Стиль», or «Трек» with its artist.
    /// </returns>
    public static string NeverKind(NeverTarget target) => target.Type switch
    {
        FeedbackTargetType.Artist => "Исполнитель",
        FeedbackTargetType.Style => "Стиль",
        _ => target.Artist is { Length: > 0 } artist ? "Трек · " + artist : "Трек",
    };

    /// <summary>
    /// The message after a target was excluded.
    /// </summary>
    /// <param name="type">
    /// The kind of the target.
    /// </param>
    /// <returns>
    /// The text.
    /// </returns>
    public static string Excluded(FeedbackTargetType type) => type switch
    {
        FeedbackTargetType.Artist => ArtistExcluded,
        FeedbackTargetType.Style => StyleExcluded,
        _ => TrackExcluded,
    };

    /// <summary>
    /// The name of a version of a recording.
    /// </summary>
    /// <param name="version">
    /// <c>recording.version</c>.
    /// </param>
    /// <returns>
    /// The name in the plural.
    /// </returns>
    public static string Version(string version) => version switch
    {
        "live" => "Концертные",
        "remix" => "Ремиксы",
        "cover" => "Каверы",
        "sped" => "Sped up",
        "karaoke" => "Караоке",
        "instrumental" => "Инструментальные",
        _ => version,
    };

    /// <summary>
    /// The name of a language.
    /// </summary>
    /// <param name="language">
    /// The language as the names of a track tell it.
    /// </param>
    /// <returns>
    /// The name.
    /// </returns>
    public static string Language(TrackLanguage language) => language switch
    {
        TrackLanguage.Russian => "Русский",
        TrackLanguage.Latin => "Английский и другие на латинице",
        _ => "Остальные",
    };

    /// <summary>
    /// The chosen years.
    /// </summary>
    /// <param name="from">
    /// The first year, or <see langword="null"/>.
    /// </param>
    /// <param name="to">
    /// The last year, or <see langword="null"/>.
    /// </param>
    /// <returns>
    /// «1990–2005», «с 1990», «по 2005» or «Любые».
    /// </returns>
    public static string YearRange(int? from, int? to) => (from, to) switch
    {
        ({ } a, { } b) => $"{a}–{b}",
        ({ } a, null) => $"с {a}",
        (null, { } b) => $"по {b}",
        _ => AnyYears,
    };
}
