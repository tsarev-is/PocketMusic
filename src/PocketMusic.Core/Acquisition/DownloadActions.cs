using System.Text.Json;

namespace PocketMusic.Core.Acquisition;

/// <summary>
/// What the owner can do with a job (a button of its row).
/// </summary>
public enum DownloadAction
{

    /// <summary>
    /// «Выбрать версию»: opens the sheet «Нужен ваш выбор».
    /// </summary>
    ChooseVersion,

    /// <summary>
    /// «Войти» into the source.
    /// </summary>
    SignIn,

    /// <summary>
    /// «Освободить место»: opens the storage settings.
    /// </summary>
    FreeSpace,

    /// <summary>
    /// «Дать доступ»: opens the system screen of «Доступ ко всем файлам».
    /// </summary>
    GrantAccess,

    /// <summary>
    /// «Скачать по мобильной сети»: lifts the Wi-Fi rule for this job only.
    /// </summary>
    DownloadOverMobile,

    /// <summary>
    /// «Настройки сети»: the system panel of the connection.
    /// </summary>
    NetworkSettings,

    /// <summary>
    /// «Продолжить» after a pause.
    /// </summary>
    Resume,

    /// <summary>
    /// «Пауза».
    /// </summary>
    Pause,

    /// <summary>
    /// «Запустить снова» after <c>schedule()</c> refused.
    /// </summary>
    StartAgain,

    /// <summary>
    /// «Продолжить сейчас» of a job the system stopped.
    /// </summary>
    ContinueNow,

    /// <summary>
    /// «Повторить».
    /// </summary>
    Retry,

    /// <summary>
    /// «Повторить альбом»: only the missing tracks.
    /// </summary>
    RetryAlbum,

    /// <summary>
    /// «Другой источник».
    /// </summary>
    OtherSource,

    /// <summary>
    /// Opens «Найти и скачать» after the source of a repair failed.
    /// </summary>
    FindAndDownload,

    /// <summary>
    /// «Убрать» from the list.
    /// </summary>
    Remove,

    /// <summary>
    /// «Обновить yt-dlp».
    /// </summary>
    UpdateExtractor,

    /// <summary>
    /// «Скачать снова» after a lost file.
    /// </summary>
    DownloadAgain,

    /// <summary>
    /// «В список желаний».
    /// </summary>
    AddToWishlist,

    /// <summary>
    /// «Открыть» the track or the album in the library.
    /// </summary>
    Open,

    /// <summary>
    /// «Отменить».
    /// </summary>
    Cancel,

    /// <summary>
    /// «Подробности».
    /// </summary>
    Details,
    /// <summary>
    /// Enable the source and resume its waiting jobs.
    /// </summary>
    EnableSource,
    /// <summary>
    /// Open an explicit artist lookup for a channel.
    /// </summary>
    FindArtist,
    /// <summary>
    /// Queue another attempt for time-dependent media.
    /// </summary>
    RetryLater,

    /// <summary>
    /// Finds individual copies of the tracks still missing from the edition.
    /// </summary>
    DownloadMissingTracks,
    /// <summary>
    /// «Открыть» of a replacement candidate that waits for review: opens its row in «Нужна проверка».
    /// </summary>
    OpenReview,

    /// <summary>
    /// «Подписаться»: the offer of a subscription to the artist of a downloaded discography.
    /// </summary>
    Follow,

    /// <summary>
    /// «Добавить в библиотеку» of a nightly find that came as another recording.
    /// </summary>
    AddAnyway,

    /// <summary>
    /// «Послушать новую» of such a find.
    /// </summary>
    ListenNew,
}

/// <summary>
/// Which section of «Загрузки» a job is in.
/// </summary>
public enum DownloadSection
{
    /// <summary>
    /// «Нужно ваше действие».
    /// </summary>
    NeedsAction,

    /// <summary>
    /// «Ошибки».
    /// </summary>
    Errors,

    /// <summary>
    /// «Активные».
    /// </summary>
    Active,

    /// <summary>
    /// «Ожидают».
    /// </summary>
    Waiting,

    /// <summary>
    /// «Готово».
    /// </summary>
    Done,
}

/// <summary>
/// The table «причина > действие»: every wait and every error has its action.
/// </summary>
public static class DownloadActions
{
    /// <summary>
    /// How long «Готово» keeps a finished job.
    /// </summary>
    public static readonly TimeSpan DoneWindow = TimeSpan.FromDays(7);

    /// <summary>
    /// Whether another attempt would leave the refusal unchanged.
    /// </summary>
    public static bool IsFinalReason(DownloadReason reason) => reason is DownloadReason.Protected or DownloadReason.Private or
        DownloadReason.AgeRestricted or DownloadReason.Unsupported or DownloadReason.FormatUnsupported or DownloadReason.Bandcamp or
        DownloadReason.Channel or DownloadReason.EmptyPlaylist or DownloadReason.NoAudio or DownloadReason.MuxedOnly or
        DownloadReason.SubscriptionOnly or DownloadReason.RegionRestricted or DownloadReason.PurchaseRequired or DownloadReason.DrcOnly;

    /// <summary>
    /// The main action of a reason.
    /// </summary>
    /// <param name="reason">
    /// The reason of a wait or an error.
    /// </param>
    /// <returns>
    /// The action, or <see langword="null"/> for <see cref="DownloadReason.None"/>.
    /// </returns>
    public static DownloadAction? ForReason(DownloadReason reason) => reason switch
    {
        DownloadReason.WifiRequired => DownloadAction.DownloadOverMobile,
        DownloadReason.NoNetwork => DownloadAction.NetworkSettings,
        DownloadReason.LowSpace => DownloadAction.FreeSpace,
        DownloadReason.SignInRequired => DownloadAction.SignIn,
        DownloadReason.FileAccessRequired => DownloadAction.GrantAccess,
        DownloadReason.ChoiceRequired => DownloadAction.ChooseVersion,
        DownloadReason.ScheduleRefused => DownloadAction.StartAgain,
        DownloadReason.Blocked => DownloadAction.Retry,
        DownloadReason.Unavailable or DownloadReason.SubscriptionOnly or DownloadReason.RegionRestricted or DownloadReason.PeerUnavailable
            or DownloadReason.DrcOnly => DownloadAction.OtherSource,
        DownloadReason.PeerQueued => DownloadAction.Pause,
        DownloadReason.ConnectionLost => DownloadAction.Retry,
        DownloadReason.Protected => DownloadAction.Remove,
        DownloadReason.ExtractorBroken => DownloadAction.UpdateExtractor,
        DownloadReason.VerificationFailed or DownloadReason.CheckInterrupted => DownloadAction.Retry,
        DownloadReason.PartialAlbum => DownloadAction.RetryAlbum,
        DownloadReason.Lost => DownloadAction.DownloadAgain,
        DownloadReason.NoMatchingCopy => DownloadAction.AddToWishlist,
        DownloadReason.AlreadyInCollection or DownloadReason.AlreadyThisCopy or DownloadReason.TargetChanged => DownloadAction.Open,
        DownloadReason.AwaitingReview => DownloadAction.OpenReview,
        DownloadReason.RecheckMismatch => DownloadAction.AddAnyway,
        DownloadReason.DifferentRecording or DownloadReason.ReviewReplaced or DownloadReason.ReviewKept
            or DownloadReason.QualityNotConfirmed or DownloadReason.AlbumWaiting => DownloadAction.Open,
        DownloadReason.TargetRemoved or DownloadReason.TargetRevoked => DownloadAction.Remove,
        DownloadReason.Live => DownloadAction.RetryLater,
        DownloadReason.SourceDisabled => DownloadAction.EnableSource,
        DownloadReason.Channel => DownloadAction.FindArtist,
        DownloadReason.Private or DownloadReason.AgeRestricted or DownloadReason.Unsupported or DownloadReason.FormatUnsupported
            or DownloadReason.NoAudio or DownloadReason.MuxedOnly or DownloadReason.Bandcamp or DownloadReason.EmptyPlaylist
            or DownloadReason.PurchaseRequired => DownloadAction.Remove,
        DownloadReason.Other or DownloadReason.ResponseBroken => DownloadAction.Retry,
        _ => null,
    };

    /// <summary>
    /// The actions of a row, the main one first.
    /// </summary>
    /// <param name="job">
    /// The job.
    /// </param>
    /// <param name="hasOtherCandidates">
    /// Whether another copy can be tried («Другой источник»).
    /// </param>
    /// <returns>
    /// The actions.
    /// </returns>
    public static IReadOnlyList<DownloadAction> For(DownloadJob job, bool hasOtherCandidates = false, bool hasRetryableTracks = false, bool hasPartialEdition = false)
    {
        if (job is { Source: Sources.SourceIds.Telegram, State: DownloadState.Failed })
            return [DownloadAction.Remove, DownloadAction.Details];
        if (job is { Source: Sources.SourceIds.Soulseek, State: DownloadState.WaitingForUser, Reason: DownloadReason.ChoiceRequired })
            return job.ErrorDetail == "soulseek_peer_unavailable"
                ? [DownloadAction.ChooseVersion, DownloadAction.OtherSource, DownloadAction.AddToWishlist, DownloadAction.Cancel, DownloadAction.Details]
                : [DownloadAction.ChooseVersion, DownloadAction.AddToWishlist, DownloadAction.Cancel, DownloadAction.Details];
        if (job is { RepairFileId: not null, State: DownloadState.Failed,
            Reason: DownloadReason.Unavailable or DownloadReason.NoMatchingCopy })
            return [DownloadAction.FindAndDownload, DownloadAction.Remove, DownloadAction.Details];
        if (job is { Kind: DownloadKind.Track, Reason: DownloadReason.NoMatchingCopy, Discography: not null })
            return [];
        if (job is { Kind: DownloadKind.Album, State: DownloadState.Failed, Discography: { } album })
            return album.Handled ? [] : hasPartialEdition
                ? [DownloadAction.DownloadMissingTracks, DownloadAction.RetryAlbum, DownloadAction.AddToWishlist, DownloadAction.Remove, DownloadAction.Details]
                : [DownloadAction.RetryAlbum, DownloadAction.AddToWishlist, DownloadAction.Remove, DownloadAction.Details];
        if (job is { Kind: DownloadKind.Discography, Discography: not null, State: DownloadState.Failed })
            return [DownloadAction.RetryAlbum, DownloadAction.Remove, DownloadAction.Details];
        if (job is { Kind: DownloadKind.Discography, Discography: not null, State: DownloadState.Imported })
            return [DownloadAction.Remove];
        // A candidate the copy check left for the owner leads to its row in «Нужна проверка», not to the track.
        if (job is { State: DownloadState.Imported, Reason: DownloadReason.AwaitingReview })
            return [DownloadAction.OpenReview];
        if (job is { State: DownloadState.WaitingForUser, Reason: DownloadReason.RecheckMismatch })
            return [DownloadAction.ListenNew, DownloadAction.AddAnyway, DownloadAction.Cancel];
        var actions = new List<DownloadAction>();
        switch (job.State)
        {
            case DownloadState.Imported:
                actions.Add(DownloadAction.Open);
                if (hasRetryableTracks && job.Kind != DownloadKind.Track && job.Reason == DownloadReason.PartialAlbum)
                {
                    actions.Add(DownloadAction.RetryAlbum);
                }

                return actions;
            case DownloadState.Publishing:
                // Past the commit point: the file goes into the collection whatever the owner does now.
                return actions;
            case DownloadState.Cancelled:
                // A candidate cancelled because its track changed still leads to that track.
                if (job is { IsReplacement: true, Reason: DownloadReason.TargetChanged } || IsLostCopy(job))
                    actions.Add(DownloadAction.Open);
                if (IsLostCopy(job))
                    actions.Add(DownloadAction.Remove);
                return actions;
            case DownloadState.Paused:
                actions.Add(DownloadAction.Resume);
                actions.Add(DownloadAction.Cancel);
                return actions;
            case DownloadState.Queued when job.StopKind == StopKind.SystemStopped || job.RunsAtNight:
                actions.Add(DownloadAction.ContinueNow);
                actions.Add(DownloadAction.Pause);
                actions.Add(DownloadAction.Cancel);
                return actions;
            case DownloadState.Failed:
                var parent = !job.IsWorkItem && job.Reason != DownloadReason.EmptyPlaylist;
                var main = parent
                    ? hasRetryableTracks ? DownloadAction.RetryAlbum : DownloadAction.Remove
                    : ForReason(job.Reason) ?? DownloadAction.Retry;
                actions.Add(main);
                if (job.Reason is DownloadReason.Unavailable or DownloadReason.SubscriptionOnly or DownloadReason.RegionRestricted
                    or DownloadReason.DrcOnly)
                {
                    actions.Add(DownloadAction.Remove);
                }
                else if (job.Reason == DownloadReason.VerificationFailed && hasOtherCandidates)
                {
                    actions.Add(DownloadAction.OtherSource);
                }
                else if (job.Reason == DownloadReason.Blocked)
                {
                    actions.Add(DownloadAction.OtherSource);
                }
                else if (job is { RepairFileId: not null, Reason: DownloadReason.ExtractorBroken })
                {
                    actions.Add(DownloadAction.Retry);
                }

                if (main != DownloadAction.Remove)
                {
                    actions.Add(DownloadAction.Remove);
                }

                actions.Add(DownloadAction.Details);
                return actions.Distinct().ToList();
        }

        if (job is { Source: Sources.SourceIds.Soulseek, Reason: DownloadReason.WifiRequired })
            actions.Add(DownloadAction.NetworkSettings);
        else if (job is { Discography.Subscription: true, Reason: DownloadReason.WifiRequired })
        {
            // A download of a subscription waits for Wi-Fi: it has no «Скачать по мобильной сети».
        }
        else if (ForReason(job.Reason) is { } action && action != DownloadAction.Pause)
            actions.Add(action);

        actions.Add(DownloadAction.Pause);
        actions.Add(DownloadAction.Cancel);
        return actions;
    }

    /// <summary>
    /// The section of a job.
    /// </summary>
    /// <param name="job">
    /// The job.
    /// </param>
    /// <returns>
    /// The section, or <see langword="null"/> for a job the list does not show (cancelled).
    /// </returns>
    public static DownloadSection? SectionOf(DownloadJob job)
    {
        return job.State switch
        {
            // The copy is here, but nothing is replaced until the other tracks of its album are: that can take minutes, or a night.
            DownloadState.Imported when job.Reason == DownloadReason.AlbumWaiting => DownloadSection.Waiting,
            DownloadState.Imported => DownloadSection.Done,
            DownloadState.Cancelled => IsLostCopy(job) ? DownloadSection.Errors : IsListedCancel(job) ? DownloadSection.Done : null,
            DownloadState.Failed => DownloadSection.Errors,
            DownloadState.WaitingForUser when job.Reason == DownloadReason.LowSpace => DownloadSection.Waiting,
            // Listed under «Нужна проверка», with the copies that wait for the owner there.
            DownloadState.WaitingForUser when job is { IsWorkItem: true, Reason: DownloadReason.RecheckMismatch } => null,
            DownloadState.WaitingForUser => DownloadSection.NeedsAction,
            // «Активные» are the ones that receive or keep a file. A search for a copy and a queue at the peer only wait: a download that
            // goes on passes through both, and a row that jumped into «Активные» and back moved the list under the finger.
            DownloadState.Downloading when job.Reason == DownloadReason.PeerQueued => DownloadSection.Waiting,
            DownloadState.Downloading or DownloadState.Verifying or DownloadState.Publishing => DownloadSection.Active,
            _ => DownloadSection.Waiting,
        };
    }

    /// <summary>
    /// Whether a better copy did not come: the peer who had it left, or its file was broken. The track keeps its file, and the row says so:
    /// without it the copy would leave the list as one that replaced the file.
    /// </summary>
    /// <param name="job">
    /// The job.
    /// </param>
    /// <returns>
    /// Whether the copy was lost.
    /// </returns>
    public static bool IsLostCopy(DownloadJob job) =>
        job is { IsReplacement: true, State: DownloadState.Cancelled, Reason: DownloadReason.PeerUnavailable or DownloadReason.VerificationFailed };

    /// <summary>
    /// Whether «Очистить» takes a job off the list: everything «Готово» shows, also a replacement candidate that stopped because its track
    /// changed. A candidate that waits for review stays: its row leads to «Нужна проверка» and shows the owner's decision.
    /// </summary>
    /// <param name="job">
    /// The job.
    /// </param>
    /// <returns>
    /// Whether the job goes.
    /// </returns>
    public static bool CanClear(DownloadJob job) =>
        job is { ParentId: null, Reason: not DownloadReason.AwaitingReview } && SectionOf(job) == DownloadSection.Done;

    // The owner did not cancel these: the replacement candidate stopped because its track changed or left the library, and the
    // row says so under «Готово».
    private static bool IsListedCancel(DownloadJob job) =>
        job is { IsReplacement: true, Reason: DownloadReason.TargetChanged or DownloadReason.TargetRemoved };

    /// <summary>
    /// Groups the top-level jobs into the sections of «Загрузки», in order: «Нужно ваше действие», «Ошибки», «Активные»,
    /// «Ожидают», «Готово» (the last 7 days). Empty sections are left out.
    /// </summary>
    /// <param name="jobs">
    /// Every job.
    /// </param>
    /// <param name="now">
    /// The time now.
    /// </param>
    /// <returns>
    /// The sections with their jobs, newest first inside a section.
    /// </returns>
    public static IReadOnlyList<(DownloadSection Section, IReadOnlyList<DownloadJob> Jobs)> Group(IEnumerable<DownloadJob> jobs, DateTimeOffset now)
    {
        // A track of an album that needs the owner (a choice, a sign-in) is listed on its own under «Нужно ваше действие», even
        // while its album is downloading other tracks: the action is the track's, not the album's.
        return jobs
            .Where(j => j.ParentId is null || (j.Kind == DownloadKind.Track && SectionOf(j) == DownloadSection.NeedsAction))
            .Select(j => (Job: j, Section: SectionOf(j)))
            .Where(x => x.Section is not null)
            // A candidate that waits for review stays listed until the owner decides, however long that takes.
            .Where(x => x.Section != DownloadSection.Done || x.Job.Reason == DownloadReason.AwaitingReview
                || now - (x.Job.FinishedAt ?? x.Job.UpdatedAt) <= DoneWindow)
            .Where(x => !IsLostCopy(x.Job) || now - (x.Job.FinishedAt ?? x.Job.UpdatedAt) <= DoneWindow)
            .GroupBy(x => x.Section!.Value)
            .OrderBy(g => g.Key)
            .Select(g => (g.Key, (IReadOnlyList<DownloadJob>)g.Select(x => x.Job)
                .OrderByDescending(j => g.Key == DownloadSection.Done ? j.FinishedAt ?? j.UpdatedAt : j.CreatedAt).ThenBy(j => j.Id).ToList()))
            .ToList();
    }
}

/// <summary>
/// The copies offered for a choice, stored with the job as JSON.
/// </summary>
public static class DownloadCandidates
{
    /// <summary>
    /// Reads the copies of a job.
    /// </summary>
    /// <param name="json">
    /// <see cref="DownloadJob.CandidatesJson"/>.
    /// </param>
    /// <returns>
    /// The copies; empty when there are none or the text is broken.
    /// </returns>
    public static List<DownloadCandidate> Read(string? json)
    {
        if (string.IsNullOrEmpty(json))
        {
            return [];
        }

        try
        {
            return JsonSerializer.Deserialize(json, DownloadJson.Default.ListDownloadCandidate) ?? [];
        }
        catch (JsonException)
        {
            return [];
        }
    }

    /// <summary>
    /// Gets the ID of a candidate in its source: <see cref="DownloadCandidate.Ref"/> is <c>Source:ID</c> or the bare ID.
    /// </summary>
    /// <param name="candidate">
    /// The candidate.
    /// </param>
    /// <returns>
    /// The ID, or <see langword="null"/> when the reference is an address.
    /// </returns>
    public static string? SourceIdOf(DownloadCandidate candidate)
    {
        var reference = candidate.Ref;
        if (reference.StartsWith(candidate.Source + ":", StringComparison.Ordinal))
        {
            return reference[(candidate.Source.Length + 1)..];
        }

        return reference.Contains("://", StringComparison.Ordinal) || reference.Length == 0 ? null : reference;
    }

    /// <summary>
    /// Writes the copies of a job.
    /// </summary>
    /// <param name="candidates">
    /// The copies.
    /// </param>
    /// <returns>
    /// The JSON.
    /// </returns>
    public static string Write(IReadOnlyList<DownloadCandidate> candidates)
    {
        return JsonSerializer.Serialize(candidates.ToList(), DownloadJson.Default.ListDownloadCandidate);
    }
}
