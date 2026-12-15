using System.Globalization;
using PocketMusic.Core.Acquisition;
using PocketMusic.Core.Playback;
using PocketMusic.Core.Recommendations;
using PocketMusic.Core.Recommendations.Editions;
using PocketMusic.Core.Recommendations.Endless;
using PocketMusic.Core.Recommendations.Facets;
using PocketMusic.Core.Text;
using PocketMusic.Resources;

namespace PocketMusic.Texts;

/// <summary>
/// The texts of the generated lists, the radio, the smart shuffle and «Автопродолжение».
/// </summary>
public static class EditionTexts
{
    /// <summary>
    /// The list of the generated lists and the page of an edition.
    /// </summary>
    internal static string Title => Strings.Editions_Title;
    internal static string Subtitle => Strings.Editions_Subtitle;
    internal static string Mixes => Strings.Editions_Mixes;
    internal static string Play => Strings.Editions_Play;
    internal static string Shuffle => Strings.Editions_Shuffle;
    internal static string Save => Strings.Editions_Save;
    internal static string Saved => Strings.Editions_Saved;
    internal static string Open => Strings.Editions_Open;
    internal static string Previous => Strings.Editions_Previous;
    internal static string Delayed => Strings.Editions_Delayed;
    internal static string ColdStart => Strings.Editions_ColdStart;
    internal static string FirstBySound => Strings.Editions_FirstBySound;
    internal static string FindCopy => Strings.Editions_FindCopy;
    internal static string Loading => Strings.Editions_Loading;
    internal static string Failed => Strings.Editions_Failed;
    internal static string NothingToPlay => Strings.Editions_NothingToPlay;

    /// <summary>
    /// Releases and artists outside the collection.
    /// </summary>
    internal static string Shelf => Strings.Editions_Shelf;
    internal static string ShelfWaiting => Strings.Editions_ShelfWaiting;
    internal static string ShelfOff => Strings.Editions_ShelfOff;
    internal static string ShelfEmpty => Strings.Editions_ShelfEmpty;
    internal static string Download => Strings.Editions_Download;
    internal static string DownloadRelease => Strings.Editions_DownloadRelease;
    internal static string Discography => Strings.Editions_Discography;
    internal static string Preview => Strings.Editions_Preview;
    internal static string PreviewPending => Strings.Editions_PreviewPending;
    internal static string PreviewMissing => Strings.Editions_PreviewMissing;
    internal static string Wish => Strings.Editions_Wish;
    internal static string Wished => Strings.Editions_Wished;
    internal static string Refuse => Strings.Editions_Refuse;
    internal static string Refused => Strings.Editions_Refused;
    internal static string Queued => Strings.Editions_Queued;
    internal static string DownloadStarted => Strings.Editions_DownloadStarted;
    internal static string SearchingSource => Strings.Editions_SearchingSource;
    internal static string NoSource => Strings.Editions_NoSource;
    internal static string NoSpace => Strings.Editions_NoSpace;
    internal static string AlreadyOwned => Strings.Editions_AlreadyOwned;
    internal static string NotInCollection => Strings.Editions_NotInCollection;

    /// <summary>
    /// Radio and smart shuffle.
    /// </summary>
    internal static string MyRadio => RadioSeed.MyRadioTitle;
    internal static string MyRadioHint => Strings.Editions_MyRadioHint;
    internal static string Radio => RadioSeed.SeedRadioLabel;
    internal static string TrackRadio => Strings.Editions_TrackRadio;
    internal static string SmartShuffle => Strings.Editions_SmartShuffle;
    internal static string NothingSimilar => Strings.Editions_NothingSimilar;
    internal static string NothingSimilarAnywhere => Strings.Editions_NothingSimilarAnywhere;
    internal static string RadioEnded => Strings.Editions_RadioEnded;
    internal static string AllRested => Strings.Editions_AllRested;
    internal static string NothingToOffer => Strings.Editions_NothingToOffer;
    internal static string NothingInMood => Strings.Editions_NothingInMood;
    internal static string Inserted => Strings.Editions_Inserted;

    /// <summary>
    /// «Автопродолжение» in the queue and in the settings.
    /// </summary>
    internal static string Autoplay => Strings.Editions_Autoplay;
    internal static string AutoplayHint => Strings.Editions_AutoplayHint;
    internal static string AutoplayDefaultHint => Strings.Editions_AutoplayDefaultHint;

    /// <summary>
    /// The operation in «Внешние сервисы» and in the journal of what the app sent.
    /// </summary>
    internal static string Candidates => Strings.Editions_Candidates;
    internal static string CandidatesHint => Strings.Editions_CandidatesHint;

    /// <summary>
    /// What stands in the place of the two lists of the sound on «Главная» before they come out.
    /// </summary>
    internal static string MoodHint => Strings.Editions_MoodHint;
    internal static string RightNowHint => Strings.Editions_RightNowHint;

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
        <= 0 => Strings.Editions_UpdatesToday,
        1 => Strings.Editions_UpdatesTomorrow,
        <= 6 => next.DayOfWeek switch
        {
            DayOfWeek.Monday => Strings.Editions_UpdatesMonday,
            DayOfWeek.Tuesday => Strings.Editions_UpdatesTuesday,
            DayOfWeek.Wednesday => Strings.Editions_UpdatesWednesday,
            DayOfWeek.Thursday => Strings.Editions_UpdatesThursday,
            DayOfWeek.Friday => Strings.Editions_UpdatesFriday,
            DayOfWeek.Saturday => Strings.Editions_UpdatesSaturday,
            _ => Strings.Editions_UpdatesSunday,
        },
        _ => Loc.Format(Strings.Editions_UpdatesOn, Day(next, today)),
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
    public static string Next(EditionState state, DateOnly today) => state.NextHour is { } hour ? Loc.Format(Strings.Editions_UpdatesAt, Hour(hour)) : Next(state.Next, today);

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
    public static string Day(DateOnly day, DateOnly today) => TextFormat.Current.Date(day.ToDateTime(TimeOnly.MinValue), day.Year != today.Year);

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
        var culture = TextFormat.Current.Culture;
        var day = TextFormat.Current == TextFormat.Russian ? edition.Day.ToString("d MMM", culture) : edition.Day.ToString("MMM d", culture);
        if (TextFormat.Current == TextFormat.Russian && !day.EndsWith('.') && edition.Day.Month != 5)
            day += ".";
        return edition.Title + " · " + day + (edition.Hour is { } hour ? ", " + Hour(hour) : string.Empty);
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
        EditionHint.EverythingHeard => (Strings.Editions_Hint_EverythingHeard, Strings.Editions_Hint_EverythingHeardText),
        EditionHint.OfferedRecently => (Strings.Editions_Hint_OfferedRecently, Strings.Editions_Hint_OfferedRecentlyText),
        EditionHint.NothingNew => (Strings.Editions_Hint_NothingNew, Strings.Editions_Hint_NothingNewText),
        EditionHint.ShortHistory => (Strings.Editions_Hint_TooEarly, Strings.Editions_Hint_ShortHistoryText),
        EditionHint.NothingForgotten => (Strings.Editions_Hint_NothingForgotten, Strings.Editions_Hint_NothingForgottenText),
        EditionHint.NoListens => (Strings.Editions_Hint_NoListens, Strings.Editions_Hint_NoListensText),
        EditionHint.NoReleases => (Strings.Editions_Hint_NoReleases, Strings.Editions_Hint_NoReleasesText),
        EditionHint.SmallCollection => (Strings.Editions_Hint_SmallCollection, Strings.Editions_Hint_SmallCollectionText),
        EditionHint.NoSoundOfWeek => (Strings.Editions_Hint_TooEarly, MoodHint),
        EditionHint.QuietSlot => (Strings.Editions_Hint_TooEarly, RightNowHint),
        _ => (Strings.Editions_Hint_NotReady, Strings.Editions_Hint_NotReadyText),
    };

    internal static (string Title, string Text) Hint(EditionState state, bool soundModelOffered) =>
        state.List == EditionCatalog.WeeklyMood && !soundModelOffered
            ? (Strings.Editions_Hint_NoMoodEdition, Strings.Editions_Hint_SoundUnavailable)
            : Hint(state.Hint ?? EditionHint.NotReady);

    /// <summary>
    /// One line about a list on the page «Подборки».
    /// </summary>
    /// <param name="state">
    /// The state of the list.
    /// </param>
    /// <param name="today">
    /// Today.
    /// </param>
    /// <param name="soundModelOffered">
    /// Whether sound analysis has an installed model or the build offers the download.
    /// </param>
    /// <returns>
    /// The style and artists of a mix, the hint, or when it is updated.
    /// </returns>
    public static string Line(EditionState state, DateOnly today, bool soundModelOffered = false)
    {
        if (state.IssueId is null)
        {
            return Hint(state, soundModelOffered).Text;
        }

        var update = state.Delayed ? Delayed : Next(state, today);
        return string.Join("\n", new[] { state.Subtitle, update, state.FirstBySound ? FirstBySound : null }.Where(line => !string.IsNullOrEmpty(line)));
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
            { State: DownloadState.Imported } => Strings.Editions_Downloaded,
            { State: DownloadState.Cancelled or DownloadState.Failed } => null,
            { State: DownloadState.Paused } => Strings.Editions_Paused,
            { State: DownloadState.WaitingForNetwork } => Strings.Editions_WaitingForNetwork,
            { State: DownloadState.WaitingForUser, Reason: DownloadReason.LowSpace } => NoSpace,
            { State: DownloadState.WaitingForUser } => Strings.Editions_WaitingForUser,
            { State: DownloadState.Downloading, BytesTotal: > 0 } => Loc.Format(Strings.Editions_DownloadingPercent, DownloadTexts.Percent(job.BytesDone, job.BytesTotal)),
            { State: DownloadState.Downloading } => Strings.Editions_Downloading,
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
    /// <param name="mixes">
    /// The numbers the mixes are called by now.
    /// </param>
    /// <returns>
    /// «Моё радио», «подборки "Микс 2"», or <see langword="null"/> for a source of the owner.
    /// </returns>
    internal static string? Source(QueueSource? source, MixNumbers? mixes = null) => source switch
    {
        { Type: RecommendationSurfaces.MyRadio } => ": " + (RadioSeed.Of(source)?.Mood is { } mood ? MoodRadio(mood) : MyRadio),
        { Type: RecommendationSurfaces.Radio, Title: { Length: > 0 } title } => ": " + RadioSeed.LocalRadioTitle(title),
        { } edition when EditionCatalog.QueueTitle(edition, mixes) is { } title => " " + Loc.Format(Strings.Editions_SourceMix, title),
        _ => null,
    };
}
