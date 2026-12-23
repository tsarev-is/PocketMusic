using PocketMusic.Core.Recommendations.Endless;
using PocketMusic.Core.Recommendations.Control;
using PocketMusic.Core.Recommendations.Explanations;
using PocketMusic.Core.Recommendations.Facets;
using PocketMusic.Core.Recommendations.Graph;
using PocketMusic.Core.Recommendations.Signals;
using PocketMusic.Resources;

namespace PocketMusic.Texts;

/// <summary>
/// The texts of the recommendations: the reasons, the reactions, the session that is not counted and the settings.
/// </summary>
public static class RecommendationTexts
{
    /// <summary>
    /// The sheet «Почему этот трек» and the reactions.
    /// </summary>
    internal static string WhyTitle => Strings.Recommendations_WhyTitle;
    internal static string MoreLike => Strings.Recommendations_MoreLike;
    internal static string LessLike => Strings.Recommendations_LessLike;
    internal static string Disliked => Strings.Recommendations_Disliked;
    internal static string ExcludedMark => Strings.Recommendations_Excluded;
    internal static string ExcludeArtist => Strings.Recommendations_ExcludeArtist;

    /// <summary>
    /// The exclusion away from the track: it names the artist, and several of them are chosen from after the press.
    /// </summary>
    internal static string ExcludeNamed(IReadOnlyList<NeverTarget> artists) =>
        artists is [var only] ? Loc.Format(Strings.Recommendations_ExcludeNamed, only.Name) : ExcludeArtist;
    internal static string ReturnArtist => Strings.Recommendations_ReturnArtist;
    internal static string NotNow => Strings.Recommendations_NotNow;
    internal static string Never => Strings.Recommendations_Never;
    internal static string NeverPlay => Strings.Recommendations_NeverPlay;
    internal static string NeverTrack => Strings.Recommendations_NeverTrack;
    internal static string Noted => Strings.Recommendations_Noted;
    internal static string TrackExcluded => Strings.Recommendations_TrackExcluded;
    internal static string ArtistExcluded => Strings.Recommendations_ArtistExcluded;
    internal static string StyleExcluded => Strings.Recommendations_StyleExcluded;
    internal static string Failed => Strings.Recommendations_Failed;
    internal static string OpenTrack => Strings.Recommendations_OpenTrack;

    /// <summary>
    /// The chips of the moods and the filter of the voice.
    /// </summary>
    internal static string Moods => Strings.Recommendations_Moods;
    internal static string Voice => Strings.Recommendations_Voice;
    internal static string UnknownVoiceHint => Strings.Recommendations_UnknownVoiceHint;

    /// <summary>
    /// The session that is not counted and the playlist that is not counted.
    /// </summary>
    internal static string ExcludeSession => Strings.Recommendations_ExcludeSession;
    internal static string SessionExcluded => Strings.Recommendations_SessionExcluded;
    internal static string NotCounted => Strings.Recommendations_NotCounted;
    internal static string On => Strings.Recommendations_On;
    internal static string ExcludePlaylist => Strings.Recommendations_ExcludePlaylist;
    internal static string ExcludePlaylistHint => Strings.Recommendations_ExcludePlaylistHint;
    internal static string PlaylistExcluded => Strings.Recommendations_PlaylistExcluded;
    internal static string PlaylistCounted => Strings.Recommendations_PlaylistCounted;

    /// <summary>
    /// Similar artists on the page of an artist.
    /// </summary>
    internal static string SimilarArtists => Strings.Recommendations_SimilarArtists;
    internal static string InCollection => Strings.Recommendations_InCollection;

    /// <summary>
    /// The settings section and its sheets.
    /// </summary>
    internal static string Title => Strings.Recommendations_Title;
    internal static string NoveltyTitle => Strings.Recommendations_NoveltyTitle;
    internal static string NoveltyHint => Strings.Recommendations_NoveltyHint;
    internal static string Less => Strings.Recommendations_Less;
    internal static string More => Strings.Recommendations_More;
    internal static string Versions => Strings.Recommendations_Versions;
    internal static string Languages => Strings.Recommendations_Languages;
    internal static string AllLanguages => Strings.Recommendations_AllLanguages;
    internal static string NothingExcluded => Strings.Recommendations_NothingExcluded;
    internal static string Years => Strings.Recommendations_Years;
    internal static string AnyYears => Strings.Recommendations_AnyYears;
    internal static string YearFrom => Strings.Recommendations_YearFrom;
    internal static string YearTo => Strings.Recommendations_YearTo;
    internal static string YearsInvalid => Strings.Recommendations_YearsInvalid;
    internal static string UnknownLanguageHint => Strings.Recommendations_UnknownLanguageHint;
    internal static string UnknownYearHint => Strings.Recommendations_UnknownYearHint;
    internal static string NeverEmpty => Strings.Recommendations_NeverEmpty;
    internal static string NeverEmptyHint => Strings.Recommendations_NeverEmptyHint;
    internal static string Return => Strings.Recommendations_Return;
    internal static string Returned => Strings.Recommendations_Returned;
    internal static string Reset => Strings.Recommendations_Reset;
    internal static string ResetQuestion => Strings.Recommendations_ResetQuestion;
    internal static string ResetText => Strings.Recommendations_ResetText;
    internal static string ResetDone => Strings.Recommendations_ResetDone;
    internal static string Cancel => Strings.Recommendations_Cancel;
    internal static string Save => Strings.Recommendations_Save;

    /// <summary>
    /// The value of the slider.
    /// </summary>
    /// <param name="percent">
    /// The share of the new.
    /// </param>
    /// <returns>
    /// «Знакомое 70 %, новое 30 %».
    /// </returns>
    public static string Novelty(int percent) => Loc.Format(Strings.Recommendations_Novelty, 100 - percent, percent);

    /// <summary>
    /// The name of a mood.
    /// </summary>
    /// <param name="mood">
    /// The mood.
    /// </param>
    /// <returns>
    /// The label of its chip.
    /// </returns>
    public static string Mood(RadioMood mood) => RadioSeed.MoodTitle(mood);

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
    public static string MoodName(RadioMood mood, bool selected) =>
        Loc.Format(selected ? Strings.Recommendations_MoodSelected : Strings.Recommendations_MoodNotSelected, Mood(mood));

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
        VoiceFilter.Vocal => Strings.Recommendations_VoiceVocal,
        VoiceFilter.Instrumental => Strings.Recommendations_VoiceInstrumental,
        _ => Strings.Recommendations_VoiceAny,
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
        (ExplanationKind.SimilarTo, { } subject) => Loc.Format(Strings.Recommendations_ReasonSimilarTo, subject),
        (ExplanationKind.ListenersAlsoPlay, { } subject) => Loc.Format(Strings.Recommendations_ReasonListenersAlsoPlay, subject, reason.Artist ?? Strings.Recommendations_ReasonThisArtist),
        (ExplanationKind.MemberOf, { } subject) => Loc.Format(Strings.Recommendations_ReasonMemberOf, subject),
        (ExplanationKind.GroupWith, { } subject) => Loc.Format(Strings.Recommendations_ReasonGroupWith, subject),
        (ExplanationKind.WorkedWith, { } subject) => Loc.Format(Strings.Recommendations_ReasonWorkedWith, subject),
        (ExplanationKind.Producer, { } subject) => Loc.Format(Strings.Recommendations_ReasonProducer, subject),
        (ExplanationKind.SameLabel, { } subject) => Loc.Format(Strings.Recommendations_ReasonSameLabel, subject),
        (ExplanationKind.OwnNeighbour, { } subject) => Loc.Format(Strings.Recommendations_ReasonOwnNeighbour, subject),
        (ExplanationKind.FavoriteTrack, _) => Strings.Recommendations_ReasonFavoriteTrack,
        (ExplanationKind.FavoriteArtist, { } subject) => Loc.Format(Strings.Recommendations_ReasonFavoriteArtist, subject),
        (ExplanationKind.NewRelease, _) => Strings.Recommendations_ReasonNewRelease,
        (ExplanationKind.OwnCollection, _) => Strings.Recommendations_ReasonOwnCollection,
        (ExplanationKind.OnRepeat, _) => Strings.Recommendations_ReasonOnRepeat,
        (ExplanationKind.LongSilent, _) => Strings.Recommendations_ReasonLongSilent,
        (ExplanationKind.AddedLately, _) => Strings.Recommendations_ReasonAddedLately,
        (ExplanationKind.NewByFavorite, { } subject) => Loc.Format(Strings.Recommendations_ReasonNewByFavorite, subject),
        (ExplanationKind.NewBySimilar, { } subject) => Loc.Format(Strings.Recommendations_ReasonNewBySimilar, subject),
        (ExplanationKind.NewInStyle, _) => Strings.Recommendations_ReasonNewInStyle,
        (ExplanationKind.InCollection, { } subject) => Loc.Format(Strings.Recommendations_ReasonInCollection, subject),
        (ExplanationKind.InCollection, _) => Strings.Recommendations_ReasonOwnCollection,
        (ExplanationKind.RecapTop, _) => RecapTexts.Top(reason.Detail),
        (ExplanationKind.SimilarSound, { } subject) => Loc.Format(Strings.Recommendations_ReasonSoundsLikeTrack, subject) + (reason.Detail is { } artist ? ", " + artist : string.Empty),
        (ExplanationKind.SimilarSound, _) => Strings.Recommendations_ReasonSimilarSound,
        (ExplanationKind.MoodOfWeek, _) => Strings.Recommendations_ReasonMoodOfWeek,
        (ExplanationKind.UsualNow, { } subject) => Loc.Format(Strings.Recommendations_ReasonUsualNow, subject),
        (ExplanationKind.UsualNow, _) => Strings.Recommendations_ReasonUsualNowAny,
        (ExplanationKind.SoundsLike, { } subject) when reason.TrackId is not null => Loc.Format(Strings.Recommendations_ReasonSoundsLikeTrack, subject) + (reason.Detail is { } by ? ", " + by : string.Empty),
        (ExplanationKind.SoundsLike, { } subject) => Loc.Format(Strings.Recommendations_ReasonSoundsLike, subject),
        (ExplanationKind.TasteFacet, { } label) => Loc.Format(Strings.Recommendations_ReasonTasteFacet, label),
        _ => Strings.Recommendations_ReasonExploring,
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
        ExplanationKind.SimilarTo when reason.Detail is { } style => Loc.Format(Strings.Recommendations_EvidenceStyle, style),
        ExplanationKind.SameLabel when reason.Detail is { } label => Loc.Format(Strings.Recommendations_EvidenceLabel, label),
        ExplanationKind.MemberOf or ExplanationKind.GroupWith or ExplanationKind.WorkedWith => Strings.Recommendations_EvidenceMusicBrainz,
        ExplanationKind.Producer => Strings.Recommendations_EvidenceProducer,
        ExplanationKind.FavoriteTrack => Strings.Recommendations_EvidenceFavoriteTrack,
        ExplanationKind.NewRelease => reason.Subject,
        ExplanationKind.Exploring => Strings.Recommendations_EvidenceExploring,
        ExplanationKind.OwnCollection => Strings.Recommendations_EvidenceOwnCollection,
        ExplanationKind.OnRepeat when Times(reason.Detail) is { } times => Loc.Format(Strings.Recommendations_EvidenceOnRepeat, times),
        ExplanationKind.LongSilent when Times(reason.Detail) is { } times => Loc.Format(Strings.Recommendations_EvidenceLongSilent, times),
        ExplanationKind.AddedLately => reason.Subject,
        ExplanationKind.NewByFavorite or ExplanationKind.NewBySimilar => Strings.Recommendations_EvidenceListenBrainz,
        ExplanationKind.NewInStyle when reason.Detail is { } style => Loc.Format(Strings.Recommendations_EvidenceNewInStyle, style),
        ExplanationKind.SimilarSound or ExplanationKind.MoodOfWeek => Strings.Recommendations_EvidenceSound,
        ExplanationKind.UsualNow => Strings.Recommendations_EvidenceUsualNow,
        ExplanationKind.TasteFacet => Strings.Recommendations_EvidenceTasteFacet,
        ExplanationKind.InCollection => Strings.Recommendations_EvidenceInCollection,
        _ => null,
    };

    private static string? Times(string? detail) =>
        long.TryParse(detail, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var count) ? Core.Text.TextFormat.Number(count) : null;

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
        ArtistEdgeKind.Similar => Loc.Format(Strings.Recommendations_SimilarListeners, self, artist.Name),
        ArtistEdgeKind.Member => Loc.Format(artist.Forward ? Strings.Recommendations_ReasonMemberOf : Strings.Recommendations_ReasonGroupWith, self),
        ArtistEdgeKind.Collaboration => Strings.Recommendations_SimilarCollaboration,
        ArtistEdgeKind.Producer => Loc.Format(artist.Forward ? Strings.Recommendations_SimilarProducerOf : Strings.Recommendations_SimilarProducedBy, self),
        ArtistEdgeKind.Label => Strings.Recommendations_SimilarLabel,
        _ => Strings.Recommendations_SimilarNeighbour,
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
        FeedbackTargetType.Artist => Loc.Format(Strings.Recommendations_NeverArtist, target.Name),
        FeedbackTargetType.Style => Loc.Format(Strings.Recommendations_NeverStyle, target.Name),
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
        FeedbackTargetType.Artist => Strings.Recommendations_KindArtist,
        FeedbackTargetType.Style => Strings.Recommendations_KindStyle,
        _ => target.Artist is { Length: > 0 } artist ? Strings.Recommendations_KindTrack + " · " + artist : Strings.Recommendations_KindTrack,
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
        "live" => Strings.Recommendations_VersionLive,
        "remix" => Strings.Recommendations_VersionRemix,
        "cover" => Strings.Recommendations_VersionCover,
        "sped" => "Sped up",
        "karaoke" => Strings.Recommendations_VersionKaraoke,
        "instrumental" => Strings.Recommendations_VersionInstrumental,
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
        TrackLanguage.Russian => Strings.Recommendations_LanguageRussian,
        TrackLanguage.Latin => Strings.Recommendations_LanguageLatin,
        _ => Strings.Recommendations_LanguageOther,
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
    /// «1990-2005», «с 1990», «по 2005» or «Любые».
    /// </returns>
    public static string YearRange(int? from, int? to) => (from, to) switch
    {
        ({ } a, { } b) => $"{a}–{b}",
        ({ } a, null) => Loc.Format(Strings.Recommendations_YearsFrom, a),
        (null, { } b) => Loc.Format(Strings.Recommendations_YearsTo, b),
        _ => AnyYears,
    };
}
