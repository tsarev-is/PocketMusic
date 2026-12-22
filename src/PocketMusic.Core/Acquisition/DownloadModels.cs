namespace PocketMusic.Core.Acquisition;

/// <summary>
/// Level of a download job (<c>download_job.kind</c>).
/// </summary>
public enum DownloadKind
{
    /// <summary>
    /// One track; the only level that produces a file.
    /// </summary>
    Track,

    /// <summary>
    /// An album or a playlist: one extractor process for all of its missing tracks.
    /// </summary>
    Album,

    /// <summary>
    /// The albums of an artist.
    /// </summary>
    Discography,

    /// <summary>
    /// A shared link before it is parsed; it becomes an album or a set of tracks.
    /// </summary>
    Link,
}

/// <summary>
/// State of a download job (<c>download_job.state</c>).
/// </summary>
public enum DownloadState
{
    /// <summary>
    /// «В очереди».
    /// </summary>
    Queued,

    /// <summary>
    /// «Ищем источник»: the source and the format are being resolved.
    /// </summary>
    Resolving,

    /// <summary>
    /// «Ждёт сеть»: «Ждёт Wi-Fi» or «Нет сети».
    /// </summary>
    WaitingForNetwork,

    /// <summary>
    /// «Скачивается».
    /// </summary>
    Downloading,

    /// <summary>
    /// «На паузе»: only «Продолжить» resumes it.
    /// </summary>
    Paused,

    /// <summary>
    /// «Нужно ваше действие» or a wait the owner can end (space, access, sign-in, choice).
    /// </summary>
    WaitingForUser,

    /// <summary>
    /// «Проверяем файл».
    /// </summary>
    Verifying,

    /// <summary>
    /// «Добавляем в коллекцию».
    /// </summary>
    Publishing,

    /// <summary>
    /// «Готово»: final.
    /// </summary>
    Imported,

    /// <summary>
    /// «Ошибка» with a reason.
    /// </summary>
    Failed,

    /// <summary>
    /// «Отменено»: final.
    /// </summary>
    Cancelled,
}

/// <summary>
/// Why work stopped (<c>download_job.stop_kind</c>): the five stops the owner must be able to tell apart.
/// </summary>
public enum StopKind
{
    /// <summary>
    /// Not stopped.
    /// </summary>
    None,

    /// <summary>
    /// «Пауза» of the owner.
    /// </summary>
    UserPause,

    /// <summary>
    /// The network condition of the job is gone (stop reason 7 or a check before the start).
    /// </summary>
    Network,

    /// <summary>
    /// <c>JobScheduler.schedule()</c> refused the download.
    /// </summary>
    ScheduleRefused,

    /// <summary>
    /// The system stopped the job and keeps the right to run it again.
    /// </summary>
    SystemStopped,

    /// <summary>
    /// «Стоп» in the system task manager: the job is gone from JobScheduler.
    /// </summary>
    UserStop,
}

/// <summary>
/// Reason of a wait or of an error (<c>download_job.reason</c>); each one has its action (<see cref="DownloadActions"/>).
/// </summary>
public enum DownloadReason
{
    /// <summary>
    /// No reason.
    /// </summary>
    None,

    /// <summary>
    /// «Ждёт Wi-Fi».
    /// </summary>
    WifiRequired,

    /// <summary>
    /// «Нет сети».
    /// </summary>
    NoNetwork,

    /// <summary>
    /// «Мало места».
    /// </summary>
    LowSpace,

    /// <summary>
    /// «Нужен вход».
    /// </summary>
    SignInRequired,

    /// <summary>
    /// «Нужен доступ к файлам».
    /// </summary>
    FileAccessRequired,

    /// <summary>
    /// «Нужен ваш выбор».
    /// </summary>
    ChoiceRequired,

    /// <summary>
    /// «Система не дала запустить загрузку».
    /// </summary>
    ScheduleRefused,

    /// <summary>
    /// The source is not reachable from the current network.
    /// </summary>
    Blocked,

    /// <summary>
    /// Removed, private or age-restricted.
    /// </summary>
    Unavailable,

    /// <summary>
    /// DRM: a final refusal without «Повторить».
    /// </summary>
    Protected,

    /// <summary>
    /// The extractor could not handle the source: «Обновить yt-dlp».
    /// </summary>
    ExtractorBroken,

    /// <summary>
    /// «Файл не прошёл проверку».
    /// </summary>
    VerificationFailed,

    /// <summary>
    /// The album is downloaded in part: «Повторить альбом».
    /// </summary>
    PartialAlbum,

    /// <summary>
    /// «Файл потерян при импорте».
    /// </summary>
    Lost,

    /// <summary>
    /// «Подходящей копии нет».
    /// </summary>
    NoMatchingCopy,

    /// <summary>
    /// «Уже в коллекции»: the job ended at once with the track that was there.
    /// </summary>
    AlreadyInCollection,

    /// <summary>
    /// Any other failure (network errors after the retries, write errors).
    /// </summary>
    Other,

    /// <summary>
    /// The extractor cannot handle the address.
    /// </summary>
    Unsupported,
    /// <summary>
    /// Bandcamp requires an unavailable browser impersonation backend.
    /// </summary>
    Bandcamp,
    /// <summary>
    /// The recognized media has no compatible audio format.
    /// </summary>
    FormatUnsupported,
    /// <summary>
    /// A live broadcast or upcoming premiere may become available later.
    /// </summary>
    Live,
    /// <summary>
    /// The recording has no audio stream.
    /// </summary>
    NoAudio,
    /// <summary>
    /// Audio is available only in a video stream.
    /// </summary>
    MuxedOnly,
    /// <summary>
    /// A channel can be searched by artist but cannot be downloaded.
    /// </summary>
    Channel,
    /// <summary>
    /// The source restricts access by age.
    /// </summary>
    AgeRestricted,
    /// <summary>
    /// The recording was deleted or made private.
    /// </summary>
    Private,
    /// <summary>
    /// No playlist entry is available.
    /// </summary>
    EmptyPlaylist,
    /// <summary>
    /// The owner disabled the source.
    /// </summary>
    SourceDisabled,
    /// <summary>
    /// Without a subscription of the source only a snippet plays: «Только по подписке SoundCloud».
    /// </summary>
    SubscriptionOnly,
    /// <summary>
    /// The source does not give the item in the region of the request: «Недоступен в вашем регионе».
    /// </summary>
    RegionRestricted,
    /// Only available with a Bandcamp purchase.
    /// </summary>
    PurchaseRequired,
    /// <summary>
    /// The source returned an unreadable API response.
    /// </summary>
    ResponseBroken,
    /// <summary>
    /// A peer accepted the request and queued the transfer.
    /// </summary>
    PeerQueued,
    /// <summary>
    /// The peer is offline or did not accept the transfer.
    /// </summary>
    PeerUnavailable,
    /// <summary>
    /// The active connection broke while resolving or transferring the file.
    /// </summary>
    ConnectionLost,

    /// <summary>
    /// Every audio format of the video is a «stable volume» (<c>-drc</c>) one: «Нет обычного аудиопотока».
    /// </summary>
    DrcOnly,
    /// <summary>
    /// A replacement candidate whose track changed its primary file before the switch: «Файл трека изменился».
    /// </summary>
    TargetChanged,
    /// <summary>
    /// A replacement candidate whose track went to the trash or was deleted: «Трек удалён».
    /// </summary>
    TargetRemoved,
    /// <summary>
    /// The owner or the feature that asked for a replacement candidate withdrew it: «Замена отозвана».
    /// </summary>
    TargetRevoked,
    /// <summary>
    /// A replacement candidate has the same bytes as the track's primary file: «Уже эта копия».
    /// </summary>
    AlreadyThisCopy,
    /// <summary>
    /// The copy check sent a replacement candidate to «Нужна проверка»: «Ждёт проверки», with the conflict in
    /// <see cref="DownloadJob.ErrorDetail"/>. Not an error: the owner decides there.
    /// </summary>
    AwaitingReview,
    /// <summary>
    /// The copy check found that a replacement candidate is another recording: «Другая запись, замены нет».
    /// </summary>
    DifferentRecording,
    /// <summary>
    /// The owner accepted a candidate that waited for review and it replaced the track's file: «Заменено».
    /// </summary>
    ReviewReplaced,
    /// <summary>
    /// A candidate that waited for review did not replace the file (the owner kept it, or the decision expired):
    /// «Оставлен прежний файл».
    /// </summary>
    ReviewKept,
    /// <summary>
    /// The app closed while it checked the downloaded file: «Проверка прервалась: приложение закрылось». The file stays in
    /// staging, and only «Повторить» checks it again.
    /// </summary>
    CheckInterrupted,

    /// <summary>
    /// «Качество не подтвердилось»: the downloaded copy of «Найти копию лучше» does not give the gain the source declared; nothing is
    /// replaced, and the candidate is refused.
    /// </summary>
    QualityNotConfirmed,

    /// <summary>
    /// «Ждёт остальные треки альбома»: the track of an album replaced whole is in staging, and the album goes to the copy check only
    /// when all its tracks are there.
    /// </summary>
    AlbumWaiting,

    /// <summary>
    /// A find of the nightly recheck came as another recording than its source promised: nothing is published, the owner listens and
    /// decides in «Нужна проверка».
    /// </summary>
    RecheckMismatch,
}

/// <summary>
/// An event that may move a job to another state (<see cref="DownloadStateMachine"/>).
/// </summary>
public enum DownloadTrigger
{
    /// <summary>
    /// The executor takes a queued job.
    /// </summary>
    Start,

    /// <summary>
    /// The source started to send the file.
    /// </summary>
    Resolved,

    /// <summary>
    /// Several equal candidates: the owner chooses.
    /// </summary>
    NeedsChoice,

    /// <summary>
    /// The owner chose a candidate.
    /// </summary>
    Chosen,

    /// <summary>
    /// The file is complete in staging.
    /// </summary>
    Downloaded,

    /// <summary>
    /// The file passed the check.
    /// </summary>
    Verified,

    /// <summary>
    /// The file is published and its track is in the library.
    /// </summary>
    Published,

    /// <summary>
    /// The same item or the same bytes are already in the collection.
    /// </summary>
    AlreadyImported,

    /// <summary>
    /// «Пауза».
    /// </summary>
    Pause,

    /// <summary>
    /// «Продолжить».
    /// </summary>
    Resume,

    /// <summary>
    /// The network the job needs is missing.
    /// </summary>
    WaitForNetwork,

    /// <summary>
    /// The network the job needs is back.
    /// </summary>
    NetworkBack,

    /// <summary>
    /// The job needs something from the owner (space, access, sign-in).
    /// </summary>
    WaitForUser,

    /// <summary>
    /// What the job waited for is there now (space freed, access granted, the system accepted the job).
    /// </summary>
    Unblock,

    /// <summary>
    /// The job failed with a reason.
    /// </summary>
    Fail,

    /// <summary>
    /// «Отменить».
    /// </summary>
    Cancel,

    /// <summary>
    /// «Повторить» of a failed job.
    /// </summary>
    Retry,

    /// <summary>
    /// «Повторить» of the parent: a failed or cancelled child is queued again.
    /// </summary>
    RetryChild,

    /// <summary>
    /// The process that worked on the job is gone: continue from the confirmed step.
    /// </summary>
    Recover,

    /// <summary>
    /// The system stopped the job with a retry.
    /// </summary>
    SystemStop,

    /// <summary>
    /// «Стоп» in the system task manager.
    /// </summary>
    UserStop,

    /// <summary>
    /// <c>schedule()</c> refused the download.
    /// </summary>
    ScheduleRefused,
    /// <summary>
    /// Updates the reason of an active transfer in place.
    /// </summary>
    TransferCondition,
    /// <summary>
    /// The journal kept a replacement candidate for the owner's review, or rejected it as another recording: the job ends
    /// without an error and without a replacement yet.
    /// </summary>
    ReplacementSettled,
    /// <summary>
    /// The owner's decision in «Нужна проверка» (or its expiry) updates a candidate that waited for review.
    /// </summary>
    Reviewed,
}

/// <summary>
/// What a download produces: an item of a source.
/// </summary>
/// <param name="Source">
/// Provider name (<see cref="Metadata.Outbound.OutboundProvider"/>), for example <c>YouTubeMusic</c>.
/// </param>
/// <param name="SourceId">
/// Identifier of the item at the source.
/// </param>
/// <param name="Url">
/// Address the extractor opens.
/// </param>
/// <param name="Title">
/// Title shown in the row.
/// </param>
/// <param name="Artist">
/// Artist shown in the row.
/// </param>
/// <param name="Album">
/// Album of the item.
/// </param>
/// <param name="Index">
/// Position in the playlist of the parent (yt-dlp <c>playlist_index</c>), from 1.
/// </param>
/// <param name="ExpectedDurationMs">
/// Duration the source announced.
/// </param>
/// <param name="ExpectedSize">
/// Size the source announced.
/// </param>
/// <param name="Quality">
/// Quality label, for example «Opus 160».
/// </param>
public sealed record DownloadItem(
    string Source,
    string? SourceId,
    string? Url,
    string Title,
    string? Artist = null,
    string? Album = null,
    int? Index = null,
    long? ExpectedDurationMs = null,
    long? ExpectedSize = null,
    string? Quality = null)
{
    /// <summary>
    /// Source metadata for jobs originating from a shared or pasted link.
    /// </summary>
    public LinkMetadata? Link { get; init; }

    public Discography.DiscographyJob? Discography { get; init; }

    /// <summary>
    /// The locally determined wait or refusal before any source operation.
    /// </summary>
    public DownloadReason InitialReason { get; init; }

    /// <summary>
    /// Source artwork for this item or its full album, available to the publication pipeline.
    /// </summary>
    public DownloadArtwork? Artwork { get; init; }

    internal Metadata.CoverArt.DownloadCoverReference? Cover { get; init; }

    internal long? ExistingTrackId { get; init; }

    /// <summary>
    /// The target recording of a selected copy, when known before publication.
    /// </summary>
    public string? TargetRecordingMbid { get; init; }

    /// <summary>
    /// The identity of the item across retries: «source:id», or the address when the item has no ID.
    /// </summary>
    public string TargetRef => Discography is { Edition: { } edition, Position: { } position }
        ? edition.PositionKey(position)
        : SourceId is { Length: > 0 } id
        ? (Link?.Type == LinkType.Playlist && Source == "YouTubeMusic" ? "YouTube" : Source) + ":" + id
        : Url ?? Title;
}

/// <summary>
/// A download the owner asked for.
/// </summary>
/// <param name="Kind">
/// Level of the job.
/// </param>
/// <param name="Item">
/// The item: a track, the playlist of an album, the channel of a discography or the link.
/// </param>
/// <param name="Children">
/// Albums of a discography or tracks of an album.
/// </param>
/// <param name="WifiOnly">
/// Whether the download waits for Wi-Fi.
/// </param>
/// <param name="Candidates">
/// Copies for «Нужен ваш выбор»: with two or more, the job waits for the owner's choice before it downloads.
/// </param>
/// <param name="Recommendation">
/// The shown recommendation the owner downloads, or <see langword="null"/> for what the owner found.
/// </param>
public sealed record DownloadRequest(DownloadKind Kind, DownloadItem Item, IReadOnlyList<DownloadRequest>? Children = null, bool WifiOnly = false,
    IReadOnlyList<DownloadCandidate>? Candidates = null, RecommendedDownload? Recommendation = null);

/// <summary>
/// A recommendation from outside the collection that the owner downloads.
/// </summary>
/// <param name="ExposureId">
/// Its row in the journal of shown recommendations (<c>exposure.id</c>).
/// </param>
/// <param name="SourceCount">
/// How often the source says the track was played, or <see langword="null"/> when it says nothing.
/// </param>
public sealed record RecommendedDownload(long ExposureId, long? SourceCount = null);

/// <summary>
/// One copy offered in «Нужен ваш выбор».
/// </summary>
/// <param name="Ref">
/// Reference the job keeps when the copy is chosen.
/// </param>
/// <param name="Title">
/// Title of the copy.
/// </param>
/// <param name="Version">
/// Version label, for example «Концертная запись».
/// </param>
/// <param name="Quality">
/// Quality label.
/// </param>
/// <param name="Source">
/// Source label.
/// </param>
/// <param name="DurationMs">
/// Duration.
/// </param>
/// <param name="Url">
/// Address of the copy.
/// </param>
public sealed record DownloadCandidate(string Ref, string Title, string? Version, string? Quality, string Source, long? DurationMs, string? Url = null)
{
    /// <summary>
    /// The page of the source the copy is read from (the band of Bandcamp), when its ID alone does not name it.
    /// </summary>
    public string? PageId { get; init; }

    /// <summary>
    /// The release on that page.
    /// </summary>
    public string? ReleaseId { get; init; }
}

/// <summary>
/// A row of <c>download_job</c>.
/// </summary>
public sealed record DownloadJob
{
    /// <summary>
    /// Source metadata for jobs originating from a shared or pasted link.
    /// </summary>
    public LinkMetadata? Link { get; init; }

    public Discography.DiscographyJob? Discography { get; init; }

    /// <summary>
    /// Whether the runner can execute this job directly.
    /// </summary>
    public bool IsWorkItem => Kind == DownloadKind.Track || Kind == DownloadKind.Link && Link is not null;

    /// <summary>
    /// Gets the ID.
    /// </summary>
    public long Id { get; init; }

    /// <summary>
    /// Gets the parent job.
    /// </summary>
    public long? ParentId { get; init; }

    /// <summary>
    /// Gets the level.
    /// </summary>
    public DownloadKind Kind { get; init; }

    /// <summary>
    /// Whether AcoustID found a different recording for the published file.
    /// </summary>
    public bool OtherRecording { get; init; }

    /// <summary>
    /// Whether this completed download's album is waiting for artwork.
    /// </summary>
    public bool CoverMissing { get; init; }

    internal DownloadArtwork? Artwork { get; init; }

    /// <summary>
    /// Gets the identity of the item («source:id» or the address).
    /// </summary>
    public string TargetRef { get; init; } = "";

    /// <summary>
    /// Gets the provider name.
    /// </summary>
    public string? Source { get; init; }

    /// <summary>
    /// Gets the ID at the source.
    /// </summary>
    public string? SourceId { get; init; }

    /// <summary>
    /// Gets the address the extractor opens.
    /// </summary>
    public string? Url { get; init; }

    /// <summary>
    /// Gets the position in the playlist of the parent, from 1.
    /// </summary>
    public int? ItemIndex { get; init; }

    /// <summary>
    /// Gets the title.
    /// </summary>
    public string Title { get; init; } = "";

    /// <summary>
    /// Gets the artist.
    /// </summary>
    public string? Artist { get; init; }

    /// <summary>
    /// Gets the album.
    /// </summary>
    public string? Album { get; init; }

    /// <summary>
    /// Gets the state.
    /// </summary>
    public DownloadState State { get; init; }

    /// <summary>
    /// Gets the reason of a wait or an error.
    /// </summary>
    public DownloadReason Reason { get; init; }

    /// <summary>
    /// Gets why work stopped.
    /// </summary>
    public StopKind StopKind { get; init; }

    /// <summary>
    /// Gets how many times the job was started.
    /// </summary>
    public int Attempt { get; init; }

    /// <summary>
    /// Gets the downloaded bytes.
    /// </summary>
    public long BytesDone { get; init; }

    /// <summary>
    /// Gets the size of the file, when the source told it.
    /// </summary>
    public long? BytesTotal { get; init; }

    /// <summary>
    /// Gets the speed in bytes per second.
    /// </summary>
    public long? Speed { get; init; }

    /// <summary>
    /// Gets the format the extractor chose.
    /// </summary>
    public string? FormatId { get; init; }

    /// <summary>
    /// Gets the quality label, for example «Opus 160».
    /// </summary>
    public string? Quality { get; init; }

    /// <summary>
    /// Gets the extractor version pinned for the job.
    /// </summary>
    public string? EngineVersion { get; init; }

    /// <summary>
    /// Gets the staging folder.
    /// </summary>
    public string? StagingPath { get; init; }

    /// <summary>
    /// Gets the finished download that waits for the check and the publication.
    /// </summary>
    public string? StagedFile { get; init; }

    /// <summary>
    /// Gets the file being moved to <see cref="StagedFile"/>; after a crash the move is finished from it.
    /// </summary>
    public string? StagedFrom { get; init; }

    /// <summary>
    /// Gets a value indicating whether <see cref="StagedFile"/> passed the check; a resumed publication does not decode it again.
    /// </summary>
    public bool Verified { get; init; }

    /// <summary>
    /// Gets a value indicating whether a new attempt replaced this cancelled track; such a row is history and is not listed.
    /// </summary>
    public bool Superseded { get; init; }

    /// <summary>
    /// Gets the publication journal row.
    /// </summary>
    public long? PublishJobId { get; init; }

    /// <summary>
    /// Gets the track the job ended with.
    /// </summary>
    public long? TrackId { get; init; }

    /// <summary>
    /// Gets whether the job waits for Wi-Fi.
    /// </summary>
    public bool WifiOnly { get; init; }

    /// <summary>
    /// Gets the existing library file this job repairs, if any.
    /// </summary>
    public long? RepairFileId => RepairTarget?.FileId;

    internal DownloadRepairTarget? RepairTarget => DownloadRepairTarget.Parse(TargetRef);
    internal string? RepairCodec { get; init; }

    /// <summary>
    /// Gets the existing track this job downloads a replacement candidate for, or <see langword="null"/> for a job that adds a
    /// new track.
    /// </summary>
    public DownloadReplacement? Replacement { get; init; }

    /// <summary>
    /// Gets whether the job downloads a replacement candidate: its file goes to the logical replacement journal, never to a new
    /// track.
    /// </summary>
    public bool IsReplacement => Replacement is not null;

    /// <summary>
    /// Whether the job is a step of «Улучшение копий»: it has no row on the screen «Загрузки», never runs in the queue of the owner's
    /// downloads and gives way to them.
    /// </summary>
    public bool IsUpgrade => Replacement is { SwapKind: DataSafety.Publishing.FileSwapKind.Upgrade };

    /// <summary>
    /// The number of the permission an upgrade or a find of the nightly recheck was queued with.
    /// </summary>
    internal long? GrantEpoch { get; init; }

    /// <summary>
    /// Whether «Перепроверка желаемого» found the copy («Перепроверка» on the row).
    /// </summary>
    public bool FromRecheck { get; init; }

    /// <summary>
    /// Whether the job downloads a copy that «Заменять автоматически» chose: like an upgrade, it has no row on the screen «Загрузки».
    /// </summary>
    public bool AutoReplace { get; init; }

    /// <summary>
    /// Whether the owner pressed «Скачать и заменить» for this very copy.
    /// </summary>
    internal bool IsChosenCopy => Replacement is { SwapKind: DataSafety.Publishing.FileSwapKind.Manual } && !FromRecheck && !AutoReplace;

    /// <summary>
    /// Whether only a pass of work without a press runs the job, under the consent it was queued with: the queue of the owner's downloads leaves
    /// it alone until the owner takes it over with a press («Продолжить сейчас», «Повторить»). The finds of the nightly recheck and the copies
    /// of the automatic replacement are such jobs.
    /// </summary>
    public bool RunsAtNight => (FromRecheck || AutoReplace) && GrantEpoch is not null;

    /// <summary>
    /// Gets the chosen copy.
    /// </summary>
    public string? CandidateRef { get; init; }

    /// <summary>
    /// Gets the copies offered for a choice (JSON).
    /// </summary>
    public string? CandidatesJson { get; init; }

    /// <summary>
    /// Gets the announced duration.
    /// </summary>
    public long? ExpectedDurationMs { get; init; }

    /// <summary>
    /// Gets the announced size.
    /// </summary>
    public long? ExpectedSize { get; init; }

    /// <summary>
    /// Gets the technical code shown only in «Подробности».
    /// </summary>
    public string? ErrorDetail { get; init; }

    /// <summary>
    /// Gets the times of the stages (JSON), for «Подробности».
    /// </summary>
    public string? StageTimes { get; init; }

    /// <summary>
    /// Gets when the job was created.
    /// </summary>
    public DateTimeOffset CreatedAt { get; init; }

    /// <summary>
    /// Gets when the job last changed.
    /// </summary>
    public DateTimeOffset UpdatedAt { get; init; }

    /// <summary>
    /// Gets when the job reached a final state.
    /// </summary>
    public DateTimeOffset? FinishedAt { get; init; }

    /// <summary>
    /// Gets whether the job is in a final state.
    /// </summary>
    public bool IsFinished => State is DownloadState.Imported or DownloadState.Cancelled or DownloadState.Failed;

    /// <summary>
    /// Gets whether the job has nothing left to do (imported or cancelled).
    /// </summary>
    public bool IsTerminal => DownloadStateMachine.IsTerminal(State);

    /// <summary>
    /// Gets the provenance ID of the item: «source:id».
    /// </summary>
    public string? ProvenanceId => Source is { } source && SourceId is { Length: > 0 } id ? source + ":" + id : null;
}
