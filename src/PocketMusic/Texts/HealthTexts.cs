using PocketMusic.Core.Library.Health;
using PocketMusic.Core.Text;
using PocketMusic.Resources;

namespace PocketMusic.Texts;

/// <summary>
/// The texts of «Здоровье библиотеки», its category lists, the group of duplicates and the tag editors.
/// </summary>
public static class HealthTexts
{
    /// <summary>
    /// The report and its states.
    /// </summary>
    internal static string Title => Strings.Health_Title;
    internal static string Tidy(Health.HealthTidyState state) => state switch
    {
        Health.HealthTidyState.Off => Strings.Health_TidyOff,
        Health.HealthTidyState.Due => Strings.Health_TidyDue,
        Health.HealthTidyState.Analyzing => Strings.Health_TidyAnalyzing,
        Health.HealthTidyState.Asks => Strings.Health_TidyAsks,
        _ => Strings.Health_TidyOk,
    };
    internal static string Asked => Strings.Health_Asked;
    internal static string KeepAsTheyAre => Strings.Health_KeepAsTheyAre;
    internal static string Ok => Strings.Health_Ok;
    internal static string Clean => Strings.Health_Clean;
    internal static string CleanHint => Strings.Health_CleanHint;
    internal static string EmptyLibrary => Strings.Health_EmptyLibrary;
    internal static string EmptyLibraryHint => Strings.Health_EmptyLibraryHint;
    internal static string AddFiles => Strings.Health_AddFiles;
    internal static string LoadFailed => Strings.Health_LoadFailed;
    internal static string LoadFailedHint => Strings.Health_LoadFailedHint;
    internal static string Retry => Strings.Health_Retry;
    internal static string Loading => Strings.Health_Loading;
    internal static string More => Strings.Health_More;
    internal static string WaitingCharge => Strings.Health_WaitingCharge;
    internal static string WaitingUse => Strings.Health_WaitingUse;
    internal static string WaitingCool => Strings.Health_WaitingCool;
    internal static string WaitingAccess => Strings.Health_WaitingAccess;
    internal static string WaitingPause => Strings.Health_WaitingPause;

    /// <summary>
    /// The actions of the rows.
    /// </summary>
    internal static string EditTags => Strings.Health_EditTags;
    internal static string Recognize => Strings.Health_Recognize;
    internal static string FindCovers => Strings.Health_FindCovers;
    internal static string ChooseCover => Strings.Health_ChooseCover;
    internal static string FindBetterCopy => Strings.Health_FindBetterCopy;
    internal static string ToTrash => Strings.Health_ToTrash;
    internal static string CheckAgain => Strings.Health_CheckAgain;
    internal static string HideForFile => Strings.Health_HideForFile;
    internal static string Hide => Strings.Health_Hide;
    internal static string FindCopy => Strings.Health_FindCopy;
    internal static string FindLyrics => Strings.Health_FindLyrics;
    internal static string FixTags => Strings.Health_FixTags;
    internal static string Enable => Strings.Health_Enable;
    internal static string FixNames => Strings.Health_FixNames;
    internal static string FixAllNames => Strings.Health_FixAllNames;
    internal static string KeepNames => Strings.Health_KeepNames;
    internal static string Revert => Strings.Health_Revert;
    internal static string AcceptAll => Strings.Health_AcceptAll;
    internal static string Reverted => Strings.Health_Reverted;
    internal static string RevertChanged => Strings.Health_RevertChanged;
    internal static string KeptAsIs => Strings.Health_KeptAsIs;
    internal static string AcceptedAll => Strings.Health_AcceptedAll;

    /// <summary>
    /// The notes and messages of the categories.
    /// </summary>
    internal static string NeedsReview => Strings.Health_NeedsReview;
    internal static string NotRecognized => Strings.Health_NotRecognized;
    internal static string RecognizeOffline => Strings.Health_RecognizeOffline;
    internal static string Recognizing => Strings.Health_Recognizing;
    internal static string CoversDisabled => Strings.Health_CoversDisabled;
    internal static string WaitingNetwork => Strings.Health_WaitingNetwork;
    internal static string ServiceUnavailable => Strings.Health_ServiceUnavailable;
    internal static string NotInLrclib => Strings.Health_NotInLrclib;
    internal static string HiddenFromReport => Strings.Health_HiddenFromReport;
    internal static string MovedToTrash => Strings.Health_MovedToTrash;
    internal static string CheckQueued => Strings.Health_CheckQueued;
    internal static string NotDecodable => Strings.Health_NotDecodable;
    internal static string Rechecking => Strings.Health_Rechecking;
    internal static string Failed => Strings.Health_Failed;
    internal static string CategoryClean => Strings.Health_CategoryClean;
    internal static string LyricsUnchecked => Strings.Health_LyricsUnchecked;

    /// <summary>
    /// The group of possible duplicates.
    /// </summary>
    internal static string GroupTitle => Strings.Health_GroupTitle;
    internal static string Listen => Strings.Health_Listen;
    internal static string KeepThis => Strings.Health_KeepThis;
    internal static string KeptOn => Strings.Health_KeptOn;
    internal static string KeptOff => Strings.Health_KeptOff;
    internal static string Done => Strings.Health_Done;
    internal static string DifferentTracks => Strings.Health_DifferentTracks;
    internal static string GroupHidden => Strings.Health_GroupHidden;
    internal static string GroupChanged => Strings.Health_GroupChanged;

    /// <summary>
    /// The sheet «Найти копию лучше».
    /// </summary>
    internal static string BetterCopy => Strings.Health_BetterCopy;
    internal static string SearchingMore => Strings.Health_SearchingMore;
    internal static string AlreadyGood => Strings.Health_AlreadyGood;
    internal static string ShowOthers => Strings.Health_ShowOthers;
    internal static string NoneBetter => Strings.Health_NoneBetter;
    internal static string ToWishlist => Strings.Health_ToWishlist;
    internal static string NoNetwork => Strings.Health_NoNetwork;
    internal static string DownloadAndReplace => Strings.Health_DownloadAndReplace;
    internal static string ReplaceQueued => Strings.Health_ReplaceQueued;
    internal static string ReplaceAlreadyQueued => Strings.Health_ReplaceAlreadyQueued;
    internal static string ReplaceChanged => Strings.Health_ReplaceChanged;
    internal static string ReplaceNoAccess => Strings.Health_ReplaceNoAccess;
    internal static string CopyReplaced => Strings.Health_CopyReplaced;

    /// <summary>
    /// «Альбом не заменён: копия не скачалась».
    /// </summary>
    internal static string AlbumLost => Strings.Health_AlbumLost;
    internal static string AlbumReplaced => Strings.Health_AlbumReplaced;
    internal static string AlbumNotInCatalog => Strings.Health_AlbumNotInCatalog;
    internal static string CatalogUnavailable => Strings.Health_CatalogUnavailable;

    /// <summary>
    /// Who refused a copy: the owner, or the check of the app.
    /// </summary>
    /// <param name="reason">
    /// The reason.
    /// </param>
    /// <returns>
    /// «Вы отклонили», «Другая запись», «Качество не подтвердилось», or <see langword="null"/>.
    /// </returns>
    internal static string? Refused(PocketMusic.Core.Library.Health.RejectionReason? reason) => reason switch
    {
        PocketMusic.Core.Library.Health.RejectionReason.Owner => Strings.Health_YouRejected,
        PocketMusic.Core.Library.Health.RejectionReason.DifferentRecording => Strings.Health_OtherRecording,
        PocketMusic.Core.Library.Health.RejectionReason.NotConfirmed => Strings.Downloads_ReasonQualityNotConfirmed,
        _ => null,
    };

    /// <summary>
    /// Tells that a copy the owner pressed for did not take the place of the file.
    /// </summary>
    /// <param name="copy">
    /// The copy.
    /// </param>
    /// <returns>
    /// «Замена «Лифт» ждёт вашего решения» or «Нет замены для «Лифт»: другая запись».
    /// </returns>
    internal static string NotReplaced(PocketMusic.Core.Library.Health.CopyNotReplaced copy)
    {
        if (copy.Reason == PocketMusic.Core.Acquisition.DownloadReason.AwaitingReview)
            return Loc.Format(Strings.Health_ReplaceWaits, copy.Title);
        var why = copy.Reason == PocketMusic.Core.Acquisition.DownloadReason.DifferentRecording ? Strings.Health_OtherRecording : Strings.Downloads_ReasonQualityNotConfirmed;
        return Loc.Format(Strings.Health_NotReplaced, copy.Title, char.ToLowerInvariant(why[0]) + why[1..]);
    }

    /// <summary>
    /// «Отклонённые (1)».
    /// </summary>
    /// <param name="count">
    /// Refused candidates.
    /// </param>
    /// <returns>
    /// The row.
    /// </returns>
    internal static string RejectedRow(int count) => Loc.Format(Strings.Health_RejectedRow, TextFormat.Number(count));

    /// <summary>
    /// The hint of the summary of an import that found better copies.
    /// </summary>
    internal static string HeldHint => Strings.Health_HeldHint;

    /// <summary>
    /// «Заменено 33 трека»: the tracks of an album that got a better copy.
    /// </summary>
    /// <param name="count">
    /// The tracks.
    /// </param>
    /// <returns>
    /// The message.
    /// </returns>
    internal static string TracksReplaced(int count) =>
        Loc.Format(Loc.Plural("Health.TracksReplaced").Form(count), TextFormat.Number(count));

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
        Loc.Format(Loc.Plural("Health.BetterCopiesFound").Form(count), TextFormat.Number(count));

    /// <summary>
    /// «Заменить копиями лучше (10)».
    /// </summary>
    /// <param name="count">
    /// The files that wait.
    /// </param>
    /// <returns>
    /// The label.
    /// </returns>
    internal static string ReplaceWithBetter(int count) => Loc.Format(Strings.Health_ReplaceWithBetter, TextFormat.Number(count));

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
        ? Loc.Format(Strings.Health_Completed, TextFormat.Number(present), TextFormat.Number(total))
        : Loc.Format(Strings.Health_NotFound, Nouns.Track.Count(total - present));

    /// <summary>
    /// The tag editors.
    /// </summary>
    internal static string TrackTags => Strings.Health_TrackTags;
    internal static string AlbumTags => Strings.Health_AlbumTags;
    internal static string FieldTitle => Strings.Health_FieldTitle;
    internal static string FieldArtist => Strings.Health_FieldArtist;
    internal static string FieldAlbum => Strings.Health_FieldAlbum;
    internal static string FieldAlbumArtist => Strings.Health_FieldAlbumArtist;
    internal static string FieldYear => Strings.Health_FieldYear;
    internal static string FieldTrack => Strings.Health_FieldTrack;
    internal static string FieldDisc => Strings.Health_FieldDisc;
    internal static string FieldGenre => Strings.Health_FieldGenre;
    internal static string FieldCover => Strings.Health_FieldCover;
    internal static string PickCover => Strings.Health_PickCover;
    internal static string CoverChosen => Strings.Health_CoverChosen;
    internal static string Save => Strings.Health_Save;
    internal static string Saving => Strings.Health_Saving;
    internal static string TitleRequired => Strings.Health_TitleRequired;
    internal static string YearInvalid => Strings.Health_YearInvalid;
    internal static string NumberInvalid => Strings.Health_NumberInvalid;
    internal static string LibraryOnly => Strings.Health_LibraryOnly;
    internal static string DiscardQuestion => Strings.Health_DiscardQuestion;
    internal static string Discard => Strings.Health_Discard;
    internal static string KeepEditing => Strings.Health_KeepEditing;
    internal static string TagsChanged => Strings.Health_TagsChanged;
    internal static string SavedWaitingAccess => Strings.Health_SavedWaitingAccess;
    internal static string FileMissing => Strings.Health_FileMissing;
    internal static string FindFile => Strings.Health_FindFile;
    internal static string NotAnImage => Strings.Health_NotAnImage;

    /// <summary>
    /// What the owner has to do in a category that waits for a decision.
    /// </summary>
    /// <param name="category">
    /// The category.
    /// </param>
    /// <returns>
    /// «Послушайте копии и выберите, какую оставить»...
    /// </returns>
    internal static string Ask(HealthCategory category) => category switch
    {
        HealthCategory.Duplicates => Strings.Health_Ask_Duplicates,
        HealthCategory.ScatteredAlbums => Strings.Health_Ask_ScatteredAlbums,
        _ => Strings.Health_Ask_UntidyNames,
    };

    /// <summary>
    /// The second line of a category row: what it checks. Every row has two lines, so that the skeletons and the counts are of one height.
    /// </summary>
    /// <param name="category">
    /// The category.
    /// </param>
    /// <returns>
    /// «Нет названия или исполнителя»...
    /// </returns>
    internal static string Hint(HealthCategory category) => category switch
    {
        HealthCategory.NoTags => Strings.Health_Hint_NoTags,
        HealthCategory.LegacyTags => Strings.Health_Hint_LegacyTags,
        HealthCategory.NoCover => Strings.Health_Hint_NoCover,
        HealthCategory.Duplicates => Strings.Health_Hint_Duplicates,
        HealthCategory.Broken => Strings.Health_Hint_Broken,
        HealthCategory.Upscale => Strings.Health_Hint_Upscale,
        HealthCategory.BelowTarget => Strings.Health_Hint_BelowTarget,
        HealthCategory.Unsupported => Strings.Health_Hint_Unsupported,
        HealthCategory.UntidyNames => Strings.Health_Hint_UntidyNames,
        HealthCategory.ScatteredAlbums => Strings.Health_Hint_ScatteredAlbums,
        HealthCategory.AutoFixed => Strings.Health_Hint_AutoFixed,
        _ => Strings.Health_Hint_NoLyrics,
    };

    /// <summary>
    /// The name of a category.
    /// </summary>
    /// <param name="category">
    /// The category.
    /// </param>
    /// <returns>
    /// «Без тегов», «Без обложки»...
    /// </returns>
    internal static string Name(HealthCategory category) => category switch
    {
        HealthCategory.NoTags => Strings.Health_Name_NoTags,
        HealthCategory.LegacyTags => Strings.Health_Name_LegacyTags,
        HealthCategory.NoCover => Strings.Health_Name_NoCover,
        HealthCategory.Duplicates => Strings.Health_Name_Duplicates,
        HealthCategory.Broken => Strings.Health_Name_Broken,
        HealthCategory.Upscale => Strings.Health_Name_Upscale,
        HealthCategory.BelowTarget => Strings.Health_Name_BelowTarget,
        HealthCategory.Unsupported => Strings.Health_Name_Unsupported,
        HealthCategory.UntidyNames => Strings.Health_Name_UntidyNames,
        HealthCategory.ScatteredAlbums => Strings.Health_Name_ScatteredAlbums,
        HealthCategory.AutoFixed => Strings.Health_Name_AutoFixed,
        _ => Strings.Health_Name_NoLyrics,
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
        HealthCategory.NoCover or HealthCategory.ScatteredAlbums => Nouns.Album.Count(count),
        HealthCategory.Broken or HealthCategory.Upscale or HealthCategory.Unsupported => Nouns.File.Count(count),
        _ => Nouns.Track.Count(count),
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
        ? Loc.Format(Strings.Health_Analysis, TextFormat.Number(done), TextFormat.Number(total))
        : Loc.Format(Strings.Health_AnalysisWaiting, TextFormat.Number(done), TextFormat.Number(total), waiting);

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
    internal static string Checked(long done, long total) => Loc.Format(Strings.Health_Checked, TextFormat.Number(done), TextFormat.Number(total));

    /// <summary>
    /// «Не проверено: 40».
    /// </summary>
    /// <param name="count">
    /// Tracks never looked up.
    /// </param>
    /// <returns>
    /// The caption.
    /// </returns>
    internal static string Unchecked(int count) => Loc.Format(Strings.Health_Unchecked, TextFormat.Number(count));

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
        var khz = TextFormat.Number(Math.Round(cutoffHz / 1000m, cutoffHz % 1000 == 0 ? 0 : 1));
        var source = cutoffHz switch
        {
            <= 11500 => "64",
            <= 15500 => "96",
            <= 16500 => "128",
            <= 17500 => "160",
            <= 18500 => "192",
            _ => "256",
        };
        return Loc.Format(Strings.Health_Cutoff, khz, source);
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
        BelowTargetReason.Clip => Strings.Health_ReasonClip,
        BelowTargetReason.Transcode => Loc.Format(Strings.Health_ReasonTranscode, item.Format),
        _ => Loc.Format(Strings.Health_ReasonBelowTarget, item.Format),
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
        Loc.Format(kind == HealthBatchKind.Covers ? Strings.Health_CoversProgress : Strings.Health_LyricsProgress, TextFormat.Number(done), TextFormat.Number(total));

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
        var forms = Loc.Plural(kind == HealthBatchKind.Covers ? "Health.CoversFound" : "Health.LyricsFound");
        var text = Loc.Format(forms.Form(found), TextFormat.Number(found));
        return missing == 0 ? text : text + " · " + Loc.Format(Strings.Health_NotFoundCount, TextFormat.Number(missing));
    }

    /// <summary>
    /// How much there is to download and how fast the peer is: «790 МБ · скорость 49 КБ/с».
    /// </summary>
    /// <param name="copy">
    /// The copy.
    /// </param>
    /// <returns>
    /// The text; empty when the source tells neither.
    /// </returns>
    internal static string Delivery(CopyCandidate copy) => TextFormat.JoinParts(copy.SizeBytes is > 0 and var size ? TextFormat.Size(size) : null,
        copy.Peer is { FreeSlot: false, QueueLength: > 0 and var queue } ? Search.OnlineSearchTexts.Queue(queue) : null,
        copy.Peer is { SpeedKBps: >= 1 and var speed } ? Search.OnlineSearchTexts.Speed(speed) : null);

    /// <summary>
    /// Under a copy with a part of the album.
    /// </summary>
    internal static string OthersStay => Strings.Health_OthersStay;

    /// <summary>
    /// «альбом «Чёрный альбом»»: the release a copy of a source comes from.
    /// </summary>
    /// <param name="album">
    /// The album as the source names it.
    /// </param>
    /// <returns>
    /// The part of the row.
    /// </returns>
    internal static string FromAlbum(string album) => Loc.Format(Strings.Health_FromAlbum, album);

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
    internal static string TagsFixing(int done, int total) => Loc.Format(Strings.Health_TagsFixing, TextFormat.Number(done), TextFormat.Number(total));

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
        ? Strings.Health_TagsNotFixed
        : failed == 0 ? Loc.Format(Strings.Health_TagsFixed, TextFormat.Number(fixedCount))
        : Loc.Format(Strings.Health_TagsFixedPartly, TextFormat.Number(fixedCount), TextFormat.Number(failed));

    /// <summary>
    /// What an untidy track becomes: «Станет: Пачка сигарет», «Станет: Пачка сигарет · Кино».
    /// </summary>
    /// <param name="item">
    /// The row.
    /// </param>
    /// <returns>
    /// The line, or «Теги станут аккуратнее» when only the album or the comment changes.
    /// </returns>
    internal static string WillBe(HealthItem item) => (item.FixedTitle, item.FixedArtist) switch
    {
        ({ } title, { } artist) => Loc.Format(Strings.Health_WillBeBy, title, artist),
        ({ } title, null) => Loc.Format(Strings.Health_WillBe, title),
        (null, { } artist) => Loc.Format(Strings.Health_WillBeBy, item.Title, artist),
        _ => Strings.Health_WillChange,
    };

    /// <summary>
    /// What a track or an album fixed automatically was: «Было: 01 - Пачка сигарет», «Обложка была слишком маленькой».
    /// </summary>
    /// <param name="item">
    /// The row.
    /// </param>
    /// <returns>
    /// The line, or <see langword="null"/> when there is nothing to say.
    /// </returns>
    internal static string? Was(HealthItem item) => item.CoverReason switch
    {
        TidyCoverReason.Small => Strings.Health_CoverSmall,
        TidyCoverReason.Video => Strings.Health_CoverVideo,
        TidyCoverReason.Mixed => Strings.Health_CoverMixed,
        _ => item.BeforeTitle is { Length: > 0 } before && before != item.Title ? Loc.Format(Strings.Health_WasTitle, before) : null,
    };

    /// <summary>
    /// The choice of an edition for scattered tracks, and what became of it.
    /// </summary>
    internal static string EditionsFit => Strings.Health_EditionsFit;
    internal static string ChooseEdition => Strings.Health_ChooseEdition;
    internal static string WhichEdition => Strings.Health_WhichEdition;
    internal static string ThisEdition => Strings.Health_ThisEdition;
    internal static string EditionOn => Strings.Health_EditionOn;
    internal static string EditionOff => Strings.Health_EditionOff;
    internal static string GatherAlbum => Strings.Health_GatherAlbum;
    internal static string AlbumGathering => Strings.Health_AlbumGathering;
    internal static string AlbumGathered => Strings.Health_AlbumGathered;
    internal static string AlbumWaits => Strings.Health_AlbumWaits;
    internal static string RevertBusy => Strings.Health_RevertBusy;
    internal static string CopiesJoined => Strings.Health_CopiesJoined;

    /// <summary>
    /// «2005 · US · Дисков: 2 · есть 3 из 14».
    /// </summary>
    /// <param name="edition">
    /// The edition.
    /// </param>
    /// <returns>
    /// The line.
    /// </returns>
    internal static string Edition(AlbumEdition edition) => string.Join(" · ", new[]
    {
        edition.Year?.ToString(System.Globalization.CultureInfo.InvariantCulture),
        // MusicBrainz marks «the whole world» and «Europe» with codes nobody knows.
        edition.Country is { Length: 2 } country && country[0] != 'X' ? country : null,
        edition.Discs > 1 ? Loc.Format(Strings.Health_EditionDiscs, TextFormat.Number(edition.Discs)) : null,
        Loc.Format(Strings.Health_EditionHas, TextFormat.Number(edition.Matched), TextFormat.Number(edition.Total)),
    }.Where(part => part is not null));

    /// <summary>
    /// «Собран из разбросанных треков: 8 из 12».
    /// </summary>
    /// <param name="matched">
    /// The tracks the library has.
    /// </param>
    /// <param name="total">
    /// The tracks of the edition.
    /// </param>
    /// <returns>
    /// The line.
    /// </returns>
    internal static string Gathered(int matched, int total) => Loc.Format(Strings.Health_Gathered, TextFormat.Number(matched), TextFormat.Number(total));

    /// <summary>
    /// «Исправляем названия: 3 из 12».
    /// </summary>
    /// <param name="done">
    /// Tracks behind.
    /// </param>
    /// <param name="total">
    /// Tracks.
    /// </param>
    /// <returns>
    /// The line.
    /// </returns>
    internal static string NamesFixing(int done, int total) => Loc.Format(Strings.Health_NamesFixing, TextFormat.Number(done), TextFormat.Number(total));

    /// <summary>
    /// The snackbar of «Исправить»: «Названия исправлены: 3» or «Названия исправлены: 2 · 1 не удалось».
    /// </summary>
    /// <param name="fixedCount">
    /// Tracks whose names are tidy now.
    /// </param>
    /// <param name="failed">
    /// Tracks left as they were.
    /// </param>
    /// <returns>
    /// The snackbar.
    /// </returns>
    internal static string NamesFixed(int fixedCount, int failed) => fixedCount == 0
        ? Strings.Health_NamesNotFixed
        : failed == 0 ? Loc.Format(Strings.Health_NamesFixed, TextFormat.Number(fixedCount))
        : Loc.Format(Strings.Health_NamesFixedPartly, TextFormat.Number(fixedCount), TextFormat.Number(failed));

    /// <summary>
    /// «Перемещено в корзину: 1».
    /// </summary>
    /// <param name="count">
    /// Tracks moved.
    /// </param>
    /// <returns>
    /// The snackbar.
    /// </returns>
    internal static string Trashed(int count) => $"{MovedToTrash}: {TextFormat.Number(count)}";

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
        Loc.Format(Strings.Health_Partial, TextFormat.Number(changed), TextFormat.Number(changed + failed), TextFormat.Number(failed));

    /// <summary>
    /// «Подробнее: не изменены «Three», «Four»».
    /// </summary>
    /// <param name="titles">
    /// The tracks whose files kept their tags.
    /// </param>
    /// <returns>
    /// The message.
    /// </returns>
    internal static string FailedFiles(IEnumerable<string> titles) =>
        Loc.Format(Strings.Health_FailedFiles, string.Join(", ", titles.Select(t => Loc.Format(Strings.Health_Quoted, t))));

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
    /// «Загрузка», «Поделиться»...
    /// </returns>
    internal static string Source(string source) => source switch
    {
        "download" => Strings.Health_Source_Download,
        "share" => Strings.Health_Source_Share,
        "picker" => Strings.Health_Source_Picker,
        "inbox" => "Inbox",
        "folder_move" or "folder_copy" => Strings.Health_Source_Folder,
        _ => Strings.Health_Source_Collection,
    };
}
