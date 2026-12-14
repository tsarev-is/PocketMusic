using PocketMusic.Core.DataSafety.Publishing;
using PocketMusic.Core.Sources;
using System.Globalization;
using PocketMusic.Core.Acquisition;
using PocketMusic.Core.Text;
using PocketMusic.Resources;
using PocketMusic.Search;

namespace PocketMusic.Texts;

/// <summary>
/// The texts of «Загрузки»: statuses, reasons, actions, the notification and TalkBack. Technical codes
/// appear only in «Подробности».
/// </summary>
public static class DownloadTexts
{
    /// <summary>
    /// Snackbar feedback for shared links.
    /// </summary>
    internal static string NoLink => Strings.Downloads_NoLink;
    internal static string LinkAdded => Strings.Downloads_LinkAdded;
    internal static string AlreadyCollected => Strings.Downloads_AlreadyCollected;

    /// <summary>
    /// Track provenance labels.
    /// </summary>
    internal static string OriginHeading => Strings.Downloads_OriginHeading;
    internal static string Source => Strings.Downloads_Source;
    internal static string OpenSource => Strings.Downloads_OpenSource;
    internal static string ImportedFile => Strings.Downloads_ImportedFile;
    internal static string Official => Strings.Downloads_Official;
    internal static string VideoUpload => Strings.Downloads_VideoUpload;
    internal static string ArtistAccount => Strings.Downloads_ArtistAccount;
    internal static string Reupload => Strings.Downloads_Reupload;
    internal static string Stream => Strings.Downloads_Stream;

    /// <summary>
    /// Labels and status messages for an explicit artist lookup.
    /// </summary>
    internal static string FindAndDownload => Strings.Downloads_FindAndDownload;
    internal static string SearchCollection => Strings.Downloads_SearchCollection;
    internal static string Find => Strings.Downloads_Find;
    internal static string EnterArtist => Strings.Downloads_EnterArtist;
    internal static string FindingTracks => Strings.Downloads_FindingTracks;
    internal static string NoArtistTracks => Strings.Downloads_NoArtistTracks;
    internal static string ArtistSearchFailed => Strings.Downloads_ArtistSearchFailed;
    internal static string SubmitArtist => Strings.Downloads_SubmitArtist;

    internal static string DownloadByLink(string source) => Loc.Format(Strings.Downloads_DownloadByLink, SourceLabel(source));
    internal static string DownloadTrack(string title) => Loc.Format(Strings.Downloads_DownloadTrack, title);

    /// <summary>
    /// The reason of a SoundCloud track that is deleted, private or closed.
    /// </summary>
    public static string SoundCloudRemoved => Strings.Downloads_SoundCloudRemoved;

    /// <summary>
    /// The state of SoundCloud in «Настройки > Источники»: the state of the last operation, the share of the
    /// operations of the day that worked, as the row of YouTube says it, and the time of the last attempt; «Выключен» when it is off.
    /// </summary>
    /// <param name="state">
    /// The state from the operations of the day.
    /// </param>
    /// <param name="enabled">
    /// Whether SoundCloud is switched on.
    /// </param>
    /// <param name="zone">
    /// The time zone of the phone, or the local one.
    /// </param>
    /// <returns>
    /// «Работает · 100 % успешных за сутки · последняя попытка в 18:05», «Недоступен из текущей сети · ...», «Выключен», or that nothing
    /// was asked.
    /// </returns>
    public static string SoundCloudStatus(Core.Sources.SoundCloud.SoundCloudState state, bool enabled = true, TimeZoneInfo? zone = null)
    {
        if (!enabled)
            return Strings.Downloads_SourceOff;
        var text = state.Status switch
        {
            Core.Sources.SoundCloud.SoundCloudStatus.Working => Strings.Downloads_SourceWorking,
            Core.Sources.SoundCloud.SoundCloudStatus.Blocked => Strings.Downloads_SourceBlocked,
            Core.Sources.SoundCloud.SoundCloudStatus.NoAnswer => Strings.Downloads_SourceNoAnswer,
            Core.Sources.SoundCloud.SoundCloudStatus.Broken => Strings.Downloads_SourceBroken,
            _ => null,
        };
        if (text is null || state.LastAttempt is not { } at)
            return Strings.Downloads_NoOperations;
        var local = TimeZoneInfo.ConvertTime(at, zone ?? TimeZoneInfo.Local);
        var share = state.Total > 0 ? " · " + Loc.Format(Strings.Downloads_SuccessShare, state.Ok * 100 / state.Total) : "";
        return text + share + " · " + Loc.Format(Strings.Downloads_LastAttempt, local.ToString("HH:mm", CultureInfo.InvariantCulture));
    }

    internal static string SourceStatus(Core.Sources.YouTube.SourceHealth health)
    {
        if (health.Total == 0) return Strings.Downloads_NoOperations;
        var state = health.ExtractionErrors ? Strings.Downloads_SourceExtractionErrors
            : health.Blocked ? Strings.Downloads_SourceBlocked : Strings.Downloads_SourceWorking;
        return state + " · " + Loc.Format(Strings.Downloads_SuccessShare, health.SuccessPercent);
    }

    /// <summary>
    /// The tab and its first segment.
    /// </summary>
    public static string Downloads => Strings.Downloads_Downloads;

    /// <summary>
    /// The second segment.
    /// </summary>
    public static string Wishlist => Strings.Downloads_Wishlist;

    /// <summary>
    /// The header actions.
    /// </summary>
    public static string PauseAll => Strings.Downloads_PauseAll;
    public static string ResumeAll => Strings.Downloads_ResumeAll;
    public static string WifiOnly => Strings.Downloads_WifiOnly;

    /// <summary>
    /// The banner after «Стоп» in the task manager.
    /// </summary>
    public static string StoppedBanner => Strings.Downloads_StoppedBanner;
    public static string Continue => Strings.Downloads_Continue;

    /// <summary>
    /// The empty state of «Загрузки».
    /// </summary>
    public static string EmptyTitle => Strings.Downloads_EmptyTitle;
    public static string EmptyText => Strings.Downloads_EmptyText;
    public static string FindMusic => Strings.Downloads_FindMusic;

    /// <summary>
    /// The empty state of «Желаемое».
    /// </summary>
    public static string WishlistEmptyTitle => Strings.Downloads_WishlistEmptyTitle;
    public static string WishlistEmptyText => Strings.Downloads_WishlistEmptyText;

    /// <summary>
    /// «Очистить» of «Готово».
    /// </summary>
    public static string Clear => Strings.Downloads_Clear;

    /// <summary>
    /// The sheet «Нужен ваш выбор».
    /// </summary>
    public static string ChoiceTitle => Strings.Downloads_ChoiceTitle;
    public static string NoneFits => Strings.Downloads_NoneFits;
    public static string Preview => Strings.Downloads_Preview;

    /// <summary>
    /// The confirmation of a cancel.
    /// </summary>
    public static string KeepDownloading => Strings.Downloads_KeepDownloading;
    public static string CancelDownload => Strings.Downloads_CancelDownload;

    /// <summary>
    /// The sheet «Подробности».
    /// </summary>
    public static string Details => Strings.Downloads_Details;

    /// <summary>
    /// The notification channel and its actions.
    /// </summary>
    public static string Channel => Strings.Downloads_Channel;
    public static string Pause => Strings.Downloads_Pause;
    public static string Open => Strings.Downloads_Open;

    /// <summary>
    /// The text of the notification while an episode downloads.
    /// </summary>
    /// <param name="title">
    /// The episode.
    /// </param>
    /// <returns>
    /// The text.
    /// </returns>
    public static string Episode(string title) => Loc.Format(Strings.Downloads_Episode, title);

    /// <summary>
    /// The parent shows the progress of its tracks: «3 из 12».
    /// </summary>
    /// <param name="progress">
    /// The progress.
    /// </param>
    /// <returns>
    /// The text.
    /// </returns>
    public static string Count(DownloadProgress progress) =>
        Loc.Format(Strings.Downloads_Progress, TextFormat.Number(progress.Imported), TextFormat.Number(progress.Total));

    /// <summary>
    /// The title of a section.
    /// </summary>
    /// <param name="section">
    /// The section.
    /// </param>
    /// <returns>
    /// For example «Нужно ваше действие».
    /// </returns>
    public static string SectionTitle(DownloadSection section) => section switch
    {
        DownloadSection.NeedsAction => Strings.Downloads_SectionNeedsAction,
        DownloadSection.Errors => Strings.Downloads_SectionErrors,
        DownloadSection.Active => Strings.Downloads_SectionActive,
        DownloadSection.Waiting => Strings.Downloads_SectionWaiting,
        _ => Strings.Downloads_Done,
    };

    /// <summary>
    /// The label of an action.
    /// </summary>
    /// <param name="action">
    /// The action.
    /// </param>
    /// <returns>
    /// A verb for the button.
    /// </returns>
    public static string ActionLabel(DownloadAction action) => action switch
    {
        DownloadAction.EnableSource => Strings.Downloads_ActionEnableSource,
        DownloadAction.FindArtist => Strings.Downloads_ActionFindArtist,
        DownloadAction.RetryLater => Strings.Downloads_ActionRetryLater,
        DownloadAction.ChooseVersion => Strings.Downloads_ActionChooseVersion,
        DownloadAction.SignIn => Strings.Downloads_ActionSignIn,
        DownloadAction.FreeSpace => Strings.Downloads_ActionFreeSpace,
        DownloadAction.GrantAccess => Strings.Downloads_ActionGrantAccess,
        DownloadAction.DownloadOverMobile => Strings.Downloads_ActionDownloadOverMobile,
        DownloadAction.NetworkSettings => Strings.Downloads_ActionNetworkSettings,
        DownloadAction.Resume => Strings.Downloads_ActionResume,
        DownloadAction.Pause => Pause,
        DownloadAction.StartAgain => Strings.Downloads_ActionStartAgain,
        DownloadAction.ContinueNow => Strings.Downloads_ActionContinueNow,
        DownloadAction.Retry => Strings.Downloads_ActionRetry,
        DownloadAction.RetryAlbum => Strings.Downloads_ActionRetryAlbum,
        DownloadAction.DownloadMissingTracks => Strings.Downloads_ActionDownloadMissingTracks,
        DownloadAction.OtherSource => Strings.Downloads_ActionOtherSource,
        DownloadAction.FindAndDownload => FindAndDownload,
        DownloadAction.Remove => Strings.Downloads_ActionRemove,
        DownloadAction.UpdateExtractor => Strings.Downloads_ActionUpdateExtractor,
        DownloadAction.DownloadAgain => Strings.Downloads_ActionDownloadAgain,
        DownloadAction.AddToWishlist => Strings.Downloads_ActionAddToWishlist,
        DownloadAction.Open or DownloadAction.OpenReview => Open,
        DownloadAction.Cancel => Strings.Downloads_ActionCancel,
        DownloadAction.Follow => FollowTexts.Follow,
        DownloadAction.AddAnyway => RecheckTexts.AddAnyway,
        DownloadAction.ListenNew => RecheckTexts.Listen,
        _ => Details,
    };

    /// <summary>
    /// The label of a source.
    /// </summary>
    /// <param name="source">
    /// The provider name stored in the job.
    /// </param>
    /// <returns>
    /// For example «YouTube Music».
    /// </returns>
    public static string SourceLabel(string? source) => source switch
    {
        "Discography" => Strings.Downloads_SourceDiscography,
        "YouTubeMusic" => "YouTube Music",
        "YouTube" => "YouTube",
        "SoundCloud" => "SoundCloud",
        Core.Sources.SourceIds.Telegram => "Telegram",
        null or "" => Source,
        _ => source,
    };

    /// <summary>
    /// The first line of a row: the job's title; a replacement candidate names the track it is for,
    /// «Копия лучше для: Кино - Кукушка».
    /// </summary>
    /// <param name="job">
    /// The job.
    /// </param>
    /// <returns>
    /// The text.
    /// </returns>
    public static string RowTitle(DownloadJob job) => IsBetterCopy(job)
        ? BetterCopyFor + (job.Artist is { Length: > 0 } artist ? artist + " - " : "") + job.Title
        : job.Title;

    /// <summary>
    /// The caption of a replacement candidate row, before the track.
    /// </summary>
    public static string BetterCopyFor => Strings.Downloads_BetterCopyFor;

    // A repair downloads the same copy again and keeps its own caption «Исправление файла».
    private static bool IsBetterCopy(DownloadJob job) => job is { IsReplacement: true, RepairFileId: null };

    /// <summary>
    /// The second line of a row: source and quality, «YouTube Music · Opus 160».
    /// </summary>
    /// <param name="job">
    /// The job.
    /// </param>
    /// <returns>
    /// The text.
    /// </returns>
    public static string SourceLine(DownloadJob job) =>
        (job.RepairFileId is not null ? Strings.Downloads_FileRepair + " · " : "")
        + (job is { Kind: DownloadKind.Album, Discography.Subscription: true } ? FollowTexts.DownloadLabel + " · " : "")
        + (job is { FromRecheck: true, ParentId: null } ? RecheckTexts.Label + " · " : "")
        + (job.Quality is { Length: > 0 } quality ? SourceLabel(job.Source) + " · " + quality : SourceLabel(job.Source))
        + (job.Link?.EditionMismatch == true ? " · " + Strings.Downloads_EditionMismatch : "");

    /// <summary>
    /// A copy in the sheet «Нужен ваш выбор»: title, version, source, quality and length.
    /// </summary>
    /// <param name="candidate">
    /// The copy.
    /// </param>
    /// <returns>
    /// The text.
    /// </returns>
    public static string CandidateLine(DownloadCandidate candidate)
    {
        var parts = new List<string> { candidate.Title };
        if (candidate.Version is { Length: > 0 } version)
        {
            parts.Add(version);
        }

        parts.Add(SourceLabel(candidate.Source));
        if (candidate.Quality is { Length: > 0 } quality)
        {
            parts.Add(quality);
        }

        if (candidate.DurationMs is { } ms && ms > 0)
        {
            parts.Add(Length(ms));
        }

        return string.Join(" · ", parts);
    }

    private static string Length(long ms)
    {
        var length = TimeSpan.FromMilliseconds(ms);
        return length.ToString(length.TotalHours >= 1 ? @"h\:mm\:ss" : @"m\:ss", CultureInfo.InvariantCulture);
    }

    /// <summary>
    /// An edition offered for an album of «Желаемое»: the version, the artist, the source, the tracks, the quality and the length.
    /// </summary>
    internal static string AlbumLine(Core.Acquisition.Discography.DiscographyEdition edition) => AlbumLine(edition.Title, edition.Artist, edition.Date,
        edition.Source, Nouns.Track.Count(edition.Tracks.Count), null, edition.Tracks.Select(track => track.DurationMs));

    /// <summary>
    /// A copy that lacks some tracks of the edition the owner chose.
    /// </summary>
    internal static string AlbumLine(Core.Acquisition.Discography.AlbumCandidate copy, int total) => AlbumLine(copy.Copy.Title, copy.Copy.Artist, null, copy.Copy.Source,
        Loc.Format(Strings.Downloads_Progress, copy.Matches.Count, Nouns.Track.Count(total)), copy.Copy.Format, copy.Matches.Values.Select(track => track.DurationMs));

    private static string AlbumLine(string title, string? artist, string? date, string source, string tracks, Core.Sources.AudioFormat? format,
        IEnumerable<long?> lengths)
    {
        var versions = PocketMusic.Core.Search.Online.VersionLabels.Of(PocketMusic.Core.Search.Matching.RecordingMatcher.VersionOf(title));
        var known = lengths.ToList();
        return string.Join(" · ", new[]
        {
            title, versions.Count > 0 ? string.Join(" · ", versions) : null, artist, date, SourceLabel(source), tracks,
            format is null ? Strings.Downloads_QualityUnknown : new PocketMusic.Core.Search.Matching.QualityFacts(format.Codec, format.BitrateKbps).Caption,
            known.Count > 0 && known.All(length => length > 0) ? Length(known.Sum(length => length!.Value)) : null,
        }.Where(part => !string.IsNullOrEmpty(part)));
    }

    /// <summary>
    /// The track whose fragment stands for an album copy.
    /// </summary>
    internal static DownloadCandidate SampleOf(Core.Acquisition.Discography.AlbumCopy copy, Core.Acquisition.Discography.AlbumCopyTrack track) =>
        new(copy.Source + ":" + track.Id, track.Title, null, null, copy.Source, track.DurationMs, track.Url)
        {
            PageId = copy.Page?.PageId, ReleaseId = copy.Page?.ReleaseId,
        };

    /// <summary>
    /// The short status of a row, without bytes and speed.
    /// </summary>
    /// <param name="job">
    /// The job.
    /// </param>
    /// <param name="progress">
    /// The progress of a parent, or <see langword="null"/> for a track.
    /// </param>
    /// <returns>
    /// The status.
    /// </returns>
    public static string Status(DownloadJob job, DownloadProgress? progress = null) => job.State switch
    {
        DownloadState.Failed when job.Source == SourceIds.Telegram =>
            job.ErrorDetail?.StartsWith("archive_rejected", StringComparison.Ordinal) == true ? Strings.Downloads_ArchiveRejected : Strings.Downloads_DownloadFailed,
        _ when job.Reason == DownloadReason.ConnectionLost => Strings.Downloads_ConnectionLost,
        _ when job.Reason == DownloadReason.PeerQueued => int.TryParse(job.ErrorDetail, out var position)
            ? Loc.Format(Strings.Downloads_PeerQueuedAt, position) : Strings.Downloads_PeerQueued,
        _ when job.Source == SourceIds.Soulseek && job.Reason == DownloadReason.ChoiceRequired && job.ErrorDetail == "soulseek_peer_unavailable"
            => Strings.Downloads_ChoicePeerUnavailable,
        DownloadState.Queued when job.Source == SourceIds.Soulseek && job.StopKind == StopKind.None => Strings.Downloads_WaitingInLine,
        DownloadState.Failed when job is { RepairFileId: not null, Reason: DownloadReason.Unavailable } => Strings.Downloads_SourceUnavailable,
        DownloadState.Failed when job is { IsReplacement: true, ErrorDetail: "source_changed" } => Reason(DownloadReason.TargetChanged),
        DownloadState.Publishing when job.IsReplacement => Strings.Downloads_ReplacingFile,
        _ when DownloadActions.IsLostCopy(job) => Strings.Downloads_CopyLost,
        DownloadState.Cancelled when job is { IsReplacement: true, Reason: not DownloadReason.None } => Reason(job.Reason),
        DownloadState.Imported when job.Reason == DownloadReason.AwaitingReview => AwaitingReview(job.ErrorDetail),
        DownloadState.Imported when job.Reason is DownloadReason.AlreadyThisCopy or DownloadReason.DifferentRecording
            or DownloadReason.ReviewReplaced or DownloadReason.ReviewKept or DownloadReason.QualityNotConfirmed
            or DownloadReason.AlbumWaiting => Reason(job.Reason),
        DownloadState.Failed when job.ErrorDetail == "album_format_mismatch" => Strings.Downloads_AlbumFormatMismatch,
        _ when job is { Kind: DownloadKind.Discography, Discography: not null, State: DownloadState.Failed or DownloadState.Imported }
            && progress is { } result => Loc.Format(Strings.Downloads_DownloadedOf, result.AlbumsDone, result.Albums) +
                (result.NotFound > 0 ? " · " + Loc.Count("Downloads.NotFound", result.NotFound) : ""),
        _ when job is { Kind: DownloadKind.Discography, Discography: not null, State: DownloadState.Downloading }
            && progress is { } batch => $"{batch.AlbumsDone}/{batch.Albums} {Nouns.Album.Form(batch.Albums)} · {Tracks(batch)}",
        _ when job is { Kind: DownloadKind.Album, Discography.Handled: true } => Strings.Downloads_RemovedFromErrors,
        _ when job is { Kind: DownloadKind.Album, Discography: not null, Reason: DownloadReason.NoMatchingCopy } => Strings.Downloads_NoSource,
        _ when job is { Kind: DownloadKind.Album, Discography: not null, Reason: DownloadReason.PartialAlbum }
            && progress is { } partial => Loc.Format(job.Source == SourceIds.Soulseek ? Strings.Downloads_DownloadedOf : Strings.Downloads_Progress,
                partial.Imported, partial.Total),
        DownloadState.Queued when job.RunsAtNight => RecheckTexts.NextNight,
        DownloadState.Queued when job.StopKind == StopKind.SystemStopped => Strings.Downloads_SystemStopped,
        DownloadState.Queued or DownloadState.Downloading or DownloadState.Failed or DownloadState.Imported when job.Reason != DownloadReason.EmptyPlaylist && job.Link is { Available: int available, Total: int total } && available < total =>
            Loc.Format(Strings.Downloads_PartialPlaylist, available, total),
        DownloadState.Queued => Strings.Downloads_Queued,
        _ when job.Reason == DownloadReason.Live && job.ErrorDetail == "is_upcoming" => Strings.Downloads_PremiereNotStarted,
        _ when job.Source == "SoundCloud" && job.Reason is DownloadReason.Unavailable or DownloadReason.Private => SoundCloudRemoved,
        _ when job.Link is not null && job.Reason == DownloadReason.Unavailable => Strings.Downloads_Unavailable,
        _ when job.ParentId is not null && job.Reason == DownloadReason.Private => Strings.Downloads_DeletedOrUnavailable,
        DownloadState.Resolving when job.Kind == DownloadKind.Link => Strings.Downloads_ReadingLink,
        DownloadState.Resolving => Strings.Downloads_FindingSource,
        DownloadState.Downloading when progress is not null => Count(progress),
        DownloadState.Downloading => Strings.Downloads_Downloading,
        DownloadState.Verifying => Strings.Downloads_CheckingFile,
        DownloadState.Publishing => Strings.Downloads_AddingToCollection,
        DownloadState.Imported when job.Reason == DownloadReason.AlreadyInCollection => AlreadyCollected,
        DownloadState.Imported when progress is not null => Loc.Format(Strings.Downloads_DoneProgress, Count(progress)),
        DownloadState.Imported => Strings.Downloads_Done,
        DownloadState.Paused when job.StopKind == StopKind.UserStop => Strings.Downloads_Stopped,
        DownloadState.Paused => Strings.Downloads_Paused,
        DownloadState.Cancelled => Strings.Downloads_Cancelled,
        DownloadState.Failed when job.Reason == DownloadReason.PartialAlbum && progress is not null =>
            Loc.Format(Strings.Downloads_PartlyDownloadedProgress, Count(progress)),
        _ => Reason(job.Reason, job.Source),
    };

    /// <summary>
    /// The status of a replacement candidate the copy check left for the owner, with why it was not replaced at once.
    /// </summary>
    /// <param name="conflict">
    /// The conflict the journal recorded (<see cref="DownloadJob.ErrorDetail"/>), or <see langword="null"/> when the
    /// comparison was only not certain.
    /// </param>
    /// <returns>
    /// «Ждёт проверки: другой ISRC» and the like.
    /// </returns>
    public static string AwaitingReview(string? conflict) => Loc.Format(Strings.Downloads_AwaitingReviewBecause, conflict switch
    {
        FileSwapService.IsrcConflict => Strings.Downloads_ConflictIsrc,
        FileSwapService.RecordingConflict => Strings.Downloads_ConflictRecording,
        _ => Strings.Downloads_ConflictUncertain,
    });

    /// <summary>
    /// What happened, for a wait or an error.
    /// </summary>
    /// <param name="reason">
    /// The reason.
    /// </param>
    /// <param name="source">
    /// The provider name, for «... недоступен из текущей сети».
    /// </param>
    /// <returns>
    /// The text.
    /// </returns>
    public static string Reason(DownloadReason reason, string? source = null) => reason switch
    {
        _ when source == SourceIds.Telegram => Strings.Downloads_DownloadFailed,
        DownloadReason.Unavailable or DownloadReason.Private when source == "SoundCloud" => SoundCloudRemoved,
        DownloadReason.SourceDisabled when source == SourceIds.Soulseek => Strings.Downloads_ReasonSoulseekOff,
        DownloadReason.PeerQueued => Strings.Downloads_PeerQueued,
        DownloadReason.PeerUnavailable => Strings.Downloads_ReasonPeerUnavailable,
        DownloadReason.ConnectionLost => Strings.Downloads_ConnectionLost,
        DownloadReason.SourceDisabled when source == "SoundCloud" => Strings.Downloads_ReasonSoundCloudOff,
        DownloadReason.SubscriptionOnly => Loc.Format(Strings.Downloads_ReasonSubscriptionOnly, SourceLabel(source is null or "" ? "SoundCloud" : source)),
        DownloadReason.RegionRestricted => Strings.Downloads_ReasonRegionRestricted,
        DownloadReason.WifiRequired => Strings.Downloads_ReasonWifiRequired,
        DownloadReason.NoNetwork when source is SourceIds.Bandcamp or SourceIds.Soulseek => Strings.Downloads_ReasonWaitingForNetwork,
        DownloadReason.NoNetwork => Strings.Downloads_ReasonNoNetwork,
        DownloadReason.LowSpace => Strings.Downloads_ReasonLowSpace,
        DownloadReason.RecheckMismatch => RecheckTexts.Mismatch,
        DownloadReason.SignInRequired => Strings.Downloads_ReasonSignInRequired,
        DownloadReason.FileAccessRequired => Strings.Downloads_ReasonFileAccessRequired,
        DownloadReason.ChoiceRequired => ChoiceTitle,
        DownloadReason.ScheduleRefused => Strings.Downloads_ReasonScheduleRefused,
        DownloadReason.Blocked => Loc.Format(Strings.Downloads_ReasonBlocked, SourceLabel(source)),
        DownloadReason.Unavailable => Strings.Downloads_ReasonUnavailable,
        DownloadReason.Protected => Strings.Downloads_ReasonProtected,
        DownloadReason.ExtractorBroken => Strings.Downloads_ReasonExtractorBroken,
        DownloadReason.VerificationFailed => Strings.Downloads_ReasonVerificationFailed,
        DownloadReason.CheckInterrupted => Strings.Downloads_ReasonCheckInterrupted,
        DownloadReason.PartialAlbum => Strings.Downloads_ReasonPartialAlbum,
        DownloadReason.Lost => Strings.Downloads_ReasonLost,
        DownloadReason.NoMatchingCopy => Strings.Downloads_ReasonNoMatchingCopy,
        DownloadReason.AlreadyInCollection => AlreadyCollected,
        DownloadReason.SourceDisabled when source == SourceIds.Bandcamp => Strings.Downloads_ReasonBandcampOff,
        DownloadReason.SourceDisabled => Strings.Downloads_ReasonYouTubeOff,
        DownloadReason.PurchaseRequired => Strings.Downloads_ReasonPurchaseRequired,
        DownloadReason.ResponseBroken when source == SourceIds.Bandcamp => OnlineSearchTexts.BandcampBroken,
        DownloadReason.ResponseBroken => Strings.Downloads_ReasonResponseBroken,
        DownloadReason.Channel => Strings.Downloads_ReasonChannel,
        DownloadReason.Unsupported => Strings.Downloads_ReasonUnsupported,
        DownloadReason.Bandcamp => Strings.Downloads_ReasonBandcamp,
        DownloadReason.EmptyPlaylist => Strings.Downloads_ReasonEmptyPlaylist,
        DownloadReason.AgeRestricted => Strings.Downloads_ReasonAgeRestricted,
        DownloadReason.Private => Strings.Downloads_ReasonPrivate,
        DownloadReason.Live => Strings.Downloads_ReasonLive,
        DownloadReason.NoAudio => Strings.Downloads_ReasonNoAudio,
        DownloadReason.MuxedOnly => Strings.Downloads_ReasonMuxedOnly,
        DownloadReason.DrcOnly => Strings.Downloads_ReasonDrcOnly,
        DownloadReason.TargetChanged => Strings.Downloads_ReasonTargetChanged,
        DownloadReason.TargetRemoved => Strings.Downloads_ReasonTargetRemoved,
        DownloadReason.TargetRevoked => Strings.Downloads_ReasonTargetRevoked,
        DownloadReason.AlreadyThisCopy => Strings.Downloads_ReasonAlreadyThisCopy,
        DownloadReason.AwaitingReview => Strings.Downloads_ReasonAwaitingReview,
        DownloadReason.DifferentRecording => Strings.Downloads_ReasonDifferentRecording,
        DownloadReason.ReviewReplaced => Strings.Downloads_ReasonReviewReplaced,
        DownloadReason.ReviewKept => Strings.Downloads_ReasonReviewKept,
        DownloadReason.QualityNotConfirmed => Strings.Downloads_ReasonQualityNotConfirmed,
        DownloadReason.AlbumWaiting => Strings.Downloads_ReasonAlbumWaiting,
        DownloadReason.FormatUnsupported => Strings.Downloads_ReasonFormatUnsupported,
        DownloadReason.Other => Strings.Downloads_ReasonOther,
        _ => "",
    };

    /// <summary>
    /// The percent of a download whose size is known: «45 %».
    /// </summary>
    /// <param name="done">
    /// Downloaded bytes.
    /// </param>
    /// <param name="total">
    /// The size.
    /// </param>
    /// <returns>
    /// The text, or an empty one when the size is unknown.
    /// </returns>
    public static string Percent(long done, long? total) =>
        total is > 0 ? Math.Clamp((int)(done * 100 / total.Value), 0, 100).ToString(CultureInfo.InvariantCulture) + " %" : "";

    /// <summary>
    /// The line of an expanded row: «12,4 / 31 МБ · 1,2 МБ/с · ~20 с», or «12,4 МБ · 1,2 МБ/с · размер неизвестен».
    /// </summary>
    /// <param name="done">
    /// Downloaded bytes.
    /// </param>
    /// <param name="total">
    /// The size, when known.
    /// </param>
    /// <param name="speed">
    /// Bytes per second.
    /// </param>
    /// <returns>
    /// The text.
    /// </returns>
    public static string Transfer(long done, long? total, long? speed)
    {
        var parts = new List<string>();
        parts.Add(total is > 0 ? Megabytes(done) + " / " + TextFormat.Size(total.Value) : Loc.Format(Strings.Downloads_Megabytes, Megabytes(done)));
        if (speed is > 0)
        {
            parts.Add(Loc.Format(Strings.Downloads_Speed, TextFormat.Size(speed.Value)));
        }

        if (total is > 0 && speed is > 0)
        {
            var seconds = Math.Max(1, (total.Value - done) / speed.Value);
            parts.Add("~" + (seconds < 60
                ? Loc.Format(Strings.Downloads_Seconds, seconds.ToString(CultureInfo.InvariantCulture))
                : TextFormat.TotalTime(TimeSpan.FromSeconds(seconds))));
        }
        else if (total is null or <= 0)
        {
            parts.Add(Strings.Downloads_SizeUnknown);
        }

        return string.Join(" · ", parts);
    }

    /// <summary>
    /// The confirmation of a cancel of an album or a discography: «Отменить загрузку альбома?».
    /// </summary>
    /// <param name="kind">
    /// The level of the job.
    /// </param>
    /// <returns>
    /// The question.
    /// </returns>
    public static string CancelQuestion(DownloadKind kind) => kind == DownloadKind.Discography
        ? Strings.Downloads_CancelDiscographyQuestion
        : Strings.Downloads_CancelAlbumQuestion;

    /// <summary>
    /// How many tracks a cancel stops: «Не скачано 7 треков».
    /// </summary>
    /// <param name="tracks">
    /// Unfinished tracks.
    /// </param>
    /// <returns>
    /// The text.
    /// </returns>
    public static string NotDownloaded(int tracks) =>
        Loc.Format(Loc.Plural("Downloads.NotDownloaded").Form(tracks), Nouns.Track.Count(tracks));

    /// <summary>
    /// The name of the button «Загрузки» TalkBack reads: «Загрузки, требуют внимания 2».
    /// </summary>
    /// <param name="attention">
    /// How many downloads wait for the owner.
    /// </param>
    /// <returns>
    /// The name, or the title when nothing waits.
    /// </returns>
    public static string ButtonName(int attention) => attention > 0 ? Loc.Format(Strings.Downloads_ButtonAttention, attention) : Downloads;

    /// <summary>
    /// The title of the tab with the dot TalkBack reads: «Библиотека, есть загрузки, требующие внимания».
    /// </summary>
    /// <param name="title">
    /// The title of the tab.
    /// </param>
    /// <returns>
    /// The title with the reason of the dot.
    /// </returns>
    public static string TabAttention(string title) => Loc.Format(Strings.Downloads_TabAttention, title);

    /// <summary>
    /// What TalkBack says when a job changes state: only «готово» and «ошибка», once, never percents.
    /// </summary>
    /// <param name="before">
    /// The job before, or <see langword="null"/> for a new job.
    /// </param>
    /// <param name="after">
    /// The job now.
    /// </param>
    /// <returns>
    /// The phrase, or <see langword="null"/> when nothing is said.
    /// </returns>
    public static string? Announcement(DownloadJob? before, DownloadJob after)
    {
        if (before is null || before.State == after.State)
        {
            return null;
        }

        return after.State switch
        {
            // A replacement candidate that ended without a switch says how, not «готово».
            DownloadState.Imported when after.Reason is DownloadReason.AwaitingReview or DownloadReason.DifferentRecording
                or DownloadReason.QualityNotConfirmed or DownloadReason.AlbumWaiting =>
                Loc.Format(Strings.Downloads_TitleStatus, after.Title, Status(after)),
            DownloadState.Imported => Loc.Format(Strings.Downloads_AnnounceDone, after.Title),
            DownloadState.Failed => Loc.Format(Strings.Downloads_AnnounceFailed, after.Title, Reason(after.Reason, after.Source)),
            _ => null,
        };
    }

    /// <summary>
    /// The one phrase of a row for TalkBack: title and state, without percents.
    /// </summary>
    /// <param name="job">
    /// The job.
    /// </param>
    /// <param name="progress">
    /// The progress of a parent.
    /// </param>
    /// <returns>
    /// The phrase.
    /// </returns>
    public static string RowName(DownloadJob job, DownloadProgress? progress = null)
    {
        var kind = job.Kind switch
        {
            DownloadKind.Album when job.Link?.Type == LinkType.Playlist => Strings.Downloads_KindPlaylist,
            DownloadKind.Album => Strings.Downloads_KindAlbum,
            DownloadKind.Discography => Strings.Downloads_KindDiscography,
            DownloadKind.Link => Strings.Downloads_KindLink,
            _ => Strings.Downloads_KindTrack,
        };
        var status = job.Reason == DownloadReason.PeerQueued ? Strings.Downloads_PeerQueuedLower
            : job.State == DownloadState.Downloading && job.Reason == DownloadReason.None && progress is null
                ? Strings.Downloads_DownloadingLower : Status(job, progress).TrimEnd('.');
        var prefix = job.RepairFileId is not null ? Strings.Downloads_FileRepair + ", "
            : IsBetterCopy(job) ? BetterCopyFor + (job.Artist is { Length: > 0 } artist ? artist + " - " : "") + job.Title + ", "
            : "";
        return prefix + Loc.Format(Strings.Downloads_RowName, kind, job.Title, status);
    }

    /// <summary>
    /// The text of the notification of the executor: «Дискография Radiohead: 6/9 альбомов · 71/112 треков» or
    /// «Скачивается "..." · 45 %».
    /// </summary>
    /// <param name="jobs">
    /// Every job.
    /// </param>
    /// <param name="runStarted">
    /// When the current run of the executor started: jobs finished since then stay in the totals until the run ends.
    /// </param>
    /// <returns>
    /// The text, or <see langword="null"/> when nothing is downloading or waiting.
    /// </returns>
    public static string? Notification(IReadOnlyList<DownloadJob> jobs, DateTimeOffset? runStarted = null)
    {
        // The totals are those of the run: what it works on and what it has finished, not what the owner paused or what
        // waits for the owner's action.
        var roots = jobs.Where(j => j.ParentId is null && InRun(j, runStarted)).ToList();
        if (!roots.Any(r => DownloadStateMachine.IsUnfinished(r.State)))
        {
            return null;
        }

        var children = jobs.Where(j => j.ParentId is not null).ToLookup(j => j.ParentId!.Value);
        List<DownloadJob> TracksOf(DownloadJob root)
        {
            if (root.Kind == DownloadKind.Track)
            {
                return [root];
            }

            var tracks = new List<DownloadJob>();
            foreach (var child in children[root.Id])
            {
                tracks.AddRange(TracksOf(child));
            }

            return tracks;
        }

        var discography = roots.FirstOrDefault(r => r is { Kind: DownloadKind.Discography, Discography: not null } &&
            DownloadStateMachine.IsUnfinished(r.State));
        if (discography is not null || roots.Count == 1)
        {
            var root = discography ?? roots[0];
            var tracks = TracksOf(root);
            var progress = DownloadAggregation.ProgressOf(tracks, root.Kind == DownloadKind.Discography ? children[root.Id].ToList() : null);
            switch (root.Kind)
            {
                case DownloadKind.Discography:
                    return Loc.Format(Strings.Downloads_NotificationDiscography, root.Artist ?? root.Title,
                        progress.AlbumsDone + "/" + progress.Albums + " " + Nouns.Album.Form(progress.Albums) + " · " + Tracks(progress));
                case DownloadKind.Track:
                    var percent = Percent(root.BytesDone, root.BytesTotal);
                    return Loc.Format(Strings.Downloads_NotificationTrack, root.Title) + (percent.Length > 0 ? " · " + percent : "");
                default:
                    return Loc.Format(Strings.Downloads_TitleStatus, root.Title, Tracks(progress));
            }
        }

        var all = roots.SelectMany(TracksOf).ToList();
        var sum = DownloadAggregation.ProgressOf(all);
        return Loc.Format(Strings.Downloads_NotificationAll, Tracks(sum));
    }

    private static bool InRun(DownloadJob root, DateTimeOffset? runStarted)
    {
        // The nightly pass works through its own finds; the notification tells the queue of the owner.
        if (root.RunsAtNight)
        {
            return false;
        }

        if (DownloadStateMachine.IsUnfinished(root.State))
        {
            return root.State is not (DownloadState.Paused or DownloadState.WaitingForUser);
        }

        return root.State == DownloadState.Imported && runStarted is { } since && root.FinishedAt >= since;
    }

    private static string Tracks(DownloadProgress progress) =>
        progress.Imported + "/" + progress.Total + " " + Nouns.Track.Form(progress.Total);

    /// <summary>
    /// The lines of «Подробности»: the code, the version of yt-dlp and the times of the stages, without addresses or secrets.
    /// </summary>
    /// <param name="job">
    /// The job.
    /// </param>
    /// <param name="zone">
    /// The time zone of the phone.
    /// </param>
    /// <returns>
    /// The lines.
    /// </returns>
    public static IReadOnlyList<string> DetailLines(DownloadJob job, TimeZoneInfo? zone = null)
    {
        zone ??= TimeZoneInfo.Local;
        var lines = new List<string>
        {
            Loc.Format(Strings.Downloads_DetailCode, job.ErrorDetail is { Length: > 0 } code ? "ACQ-" + job.Reason + "/" + code : "ACQ-" + job.Reason),
            Loc.Format(Strings.Downloads_DetailEngine, job.EngineVersion ?? Strings.Downloads_DetailNone),
        };
        if (job.StageTimes is { Length: > 0 } stages)
        {
            var map = System.Text.Json.JsonSerializer.Deserialize(stages, DownloadTextJson.Default.DictionaryStringInt64) ?? [];
            foreach (var (state, at) in map.OrderBy(p => p.Value))
            {
                var time = TimeZoneInfo.ConvertTime(DateTimeOffset.FromUnixTimeMilliseconds(at), zone);
                lines.Add(StageName(state) + ": " + time.ToString("HH:mm:ss", CultureInfo.InvariantCulture));
            }
        }

        return lines;
    }

    private static string StageName(string state) => state switch
    {
        "queued" => Strings.Downloads_Queued,
        "resolving" => Strings.Downloads_FindingSource,
        "downloading" => Strings.Downloads_Downloading,
        "verifying" => Strings.Downloads_CheckingFile,
        "container_index_retry" => Strings.Downloads_StageDownloadingAgain,
        "publishing" => Strings.Downloads_AddingToCollection,
        "imported" => Strings.Downloads_Done,
        "paused" => Strings.Downloads_Paused,
        "waiting_for_network" => Strings.Downloads_StageWaitingForNetwork,
        "waiting_for_user" => Strings.Downloads_StageWaitingForUser,
        "failed" => Strings.Downloads_StageFailed,
        "cancelled" => Strings.Downloads_Cancelled,
        _ => state,
    };

    private static string Megabytes(long bytes)
    {
        var value = Math.Round(bytes / 1_000_000m, bytes < 10_000_000 ? 1 : bytes < 100_000_000 ? 1 : 0, MidpointRounding.AwayFromZero);
        return TextFormat.Number(value);
    }
}

/// <summary>
/// Trim-safe JSON of the stage times.
/// </summary>
[System.Text.Json.Serialization.JsonSerializable(typeof(Dictionary<string, long>))]
internal sealed partial class DownloadTextJson : System.Text.Json.Serialization.JsonSerializerContext;
