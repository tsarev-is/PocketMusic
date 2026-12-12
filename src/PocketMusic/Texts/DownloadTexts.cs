using PocketMusic.Core.DataSafety.Publishing;
using PocketMusic.Core.Sources;
using System.Globalization;
using PocketMusic.Core.Acquisition;
using PocketMusic.Core.Text;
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
    internal const string NoLink = "В тексте нет ссылки",
        LinkAdded = "Ссылка добавлена в загрузки",
        AlreadyCollected = "Уже в коллекции";

    /// <summary>
    /// Track provenance labels.
    /// </summary>
    internal const string OriginHeading = "Происхождение файла",
        Source = "Источник",
        OpenSource = "Открыть источник",
        ImportedFile = "Импортирован из файла",
        Official = "официальный",
        VideoUpload = "перезаливка или видео",
        ArtistAccount = "аккаунт исполнителя",
        Reupload = "перезаливка",
        Stream = "поток";

    /// <summary>
    /// Labels and status messages for an explicit artist lookup.
    /// </summary>
    internal const string FindAndDownload = "Найти и скачать",
        SearchCollection = "Искать в коллекции",
        Find = "Найти",
        EnterArtist = "Введите имя исполнителя",
        FindingTracks = "Ищем треки",
        NoArtistTracks = "Треки не найдены",
        ArtistSearchFailed = "Не удалось найти исполнителя",
        SubmitArtist = "Нажмите «Найти» для поиска по имени";

    internal static string DownloadByLink(string source) => "Скачать по ссылке · " + SourceLabel(source);
    internal static string DownloadTrack(string title) => "Скачать · " + title;

    /// <summary>
    /// The reason of a SoundCloud track that is deleted, private or closed.
    /// </summary>
    public const string SoundCloudRemoved = "Удалён или закрыт автором";

    /// <summary>
    /// The state of SoundCloud in «Настройки → Источники»: the state of the last operation (the words of the spec), the share of the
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
    /// «Работает · 100 % успешных за сутки · последняя попытка в 18:05», «Недоступен из текущей сети · …», «Выключен», or that nothing
    /// was asked.
    /// </returns>
    public static string SoundCloudStatus(Core.Sources.SoundCloud.SoundCloudState state, bool enabled = true, TimeZoneInfo? zone = null)
    {
        if (!enabled)
            return "Выключен";
        var text = state.Status switch
        {
            Core.Sources.SoundCloud.SoundCloudStatus.Working => "Работает",
            Core.Sources.SoundCloud.SoundCloudStatus.Blocked => "Недоступен из текущей сети",
            Core.Sources.SoundCloud.SoundCloudStatus.NoAnswer => "Не отвечает",
            Core.Sources.SoundCloud.SoundCloudStatus.Broken => "Ошибка ответа",
            _ => null,
        };
        if (text is null || state.LastAttempt is not { } at)
            return "За сутки операций не было";
        var local = TimeZoneInfo.ConvertTime(at, zone ?? TimeZoneInfo.Local);
        var share = state.Total > 0 ? $" · {state.Ok * 100 / state.Total} % успешных за сутки" : "";
        return $"{text}{share} · последняя попытка в {local.ToString("HH:mm", CultureInfo.InvariantCulture)}";
    }

    internal static string SourceStatus(Core.Sources.YouTube.SourceHealth health)
    {
        if (health.Total == 0) return "За сутки операций не было";
        var state = health.ExtractionErrors ? "ошибки извлечения" : health.Blocked ? "недоступен из текущей сети" : "работает";
        return $"{state} · {health.SuccessPercent} % успешных за сутки";
    }

    /// <summary>
    /// The tab and its first segment.
    /// </summary>
    public const string Downloads = "Загрузки";

    /// <summary>
    /// The second segment.
    /// </summary>
    public const string Wishlist = "Желаемое";

    /// <summary>
    /// The header actions.
    /// </summary>
    public const string PauseAll = "Пауза всех", ResumeAll = "Продолжить все", WifiOnly = "Только по Wi-Fi";

    /// <summary>
    /// The banner after «Стоп» in the task manager.
    /// </summary>
    public const string StoppedBanner = "Загрузки приостановлены", Continue = "Продолжить";

    /// <summary>
    /// The empty state of «Загрузки».
    /// </summary>
    public const string EmptyTitle = "Загрузок нет", EmptyText = "Скачивайте из поиска или делитесь ссылкой с приложением", FindMusic = "Найти музыку";

    /// <summary>
    /// The empty state of «Желаемое».
    /// </summary>
    public const string WishlistEmptyTitle = "Пока пусто", WishlistEmptyText = "Добавляйте сюда треки и альбомы, которых нет в библиотеке";

    /// <summary>
    /// «Очистить» of «Готово».
    /// </summary>
    public const string Clear = "Очистить";

    /// <summary>
    /// The sheet «Нужен ваш выбор».
    /// </summary>
    public const string ChoiceTitle = "Нужен ваш выбор", NoneFits = "Ни один не подходит", Preview = "Послушать фрагмент";

    /// <summary>
    /// The confirmation of a cancel.
    /// </summary>
    public const string KeepDownloading = "Не отменять", CancelDownload = "Отменить загрузку";

    /// <summary>
    /// The sheet «Подробности».
    /// </summary>
    public const string Details = "Подробности";

    /// <summary>
    /// The notification channel and its actions.
    /// </summary>
    public const string Channel = "Загрузки", Pause = "Пауза", Open = "Открыть";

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
        RuNumber.Format(progress.Imported) + " из " + RuNumber.Format(progress.Total);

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
        DownloadSection.NeedsAction => "Нужно ваше действие",
        DownloadSection.Errors => "Ошибки",
        DownloadSection.Active => "Активные",
        DownloadSection.Waiting => "Ожидают",
        _ => "Готово",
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
        DownloadAction.EnableSource => "Включить",
        DownloadAction.FindArtist => "Найти исполнителя",
        DownloadAction.RetryLater => "Повторить позже",
        DownloadAction.ChooseVersion => "Выбрать версию",
        DownloadAction.SignIn => "Войти",
        DownloadAction.FreeSpace => "Освободить место",
        DownloadAction.GrantAccess => "Дать доступ",
        DownloadAction.DownloadOverMobile => "Скачать по мобильной сети",
        DownloadAction.NetworkSettings => "Настройки сети",
        DownloadAction.Resume => "Продолжить",
        DownloadAction.Pause => "Пауза",
        DownloadAction.StartAgain => "Запустить снова",
        DownloadAction.ContinueNow => "Продолжить сейчас",
        DownloadAction.Retry => "Повторить",
        DownloadAction.RetryAlbum => "Повторить альбом",
        DownloadAction.DownloadMissingTracks => "Скачать недостающие треки",
        DownloadAction.OtherSource => "Другой источник",
        DownloadAction.FindAndDownload => FindAndDownload,
        DownloadAction.Remove => "Убрать",
        DownloadAction.UpdateExtractor => "Обновить yt-dlp",
        DownloadAction.DownloadAgain => "Скачать снова",
        DownloadAction.AddToWishlist => "В список желаний",
        DownloadAction.Open or DownloadAction.OpenReview => "Открыть",
        DownloadAction.Cancel => "Отменить",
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
        "Discography" => "Дискография",
        "YouTubeMusic" => "YouTube Music",
        "YouTube" => "YouTube",
        "SoundCloud" => "SoundCloud",
        Core.Sources.SourceIds.Telegram => "Telegram",
        null or "" => "Источник",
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
    public const string BetterCopyFor = "Копия лучше для: ";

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
        (job.RepairFileId is not null ? "Исправление файла · " : "")
        + (job is { Kind: DownloadKind.Album, Discography.Subscription: true } ? FollowTexts.DownloadLabel + " · " : "")
        + (job is { FromRecheck: true, ParentId: null } ? RecheckTexts.Label + " · " : "")
        + (job.Quality is { Length: > 0 } quality ? SourceLabel(job.Source) + " · " + quality : SourceLabel(job.Source))
        + (job.Link?.EditionMismatch == true ? " · Расхождение с изданием" : "");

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
        edition.Source, RuPlural.Track.Count(edition.Tracks.Count), null, edition.Tracks.Select(track => track.DurationMs));

    /// <summary>
    /// A copy that lacks some tracks of the edition the owner chose.
    /// </summary>
    internal static string AlbumLine(Core.Acquisition.Discography.AlbumCandidate copy, int total) => AlbumLine(copy.Copy.Title, copy.Copy.Artist, null, copy.Copy.Source,
        $"{copy.Matches.Count} из {RuPlural.Track.Count(total)}", copy.Copy.Format, copy.Matches.Values.Select(track => track.DurationMs));

    private static string AlbumLine(string title, string? artist, string? date, string source, string tracks, Core.Sources.AudioFormat? format,
        IEnumerable<long?> lengths)
    {
        var versions = PocketMusic.Core.Search.Online.VersionLabels.Of(PocketMusic.Core.Search.Matching.RecordingMatcher.VersionOf(title));
        var known = lengths.ToList();
        return string.Join(" · ", new[]
        {
            title, versions.Count > 0 ? string.Join(" · ", versions) : null, artist, date, SourceLabel(source), tracks,
            format is null ? "качество не указано" : new PocketMusic.Core.Search.Matching.QualityFacts(format.Codec, format.BitrateKbps).Caption,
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
            job.ErrorDetail?.StartsWith("archive_rejected", StringComparison.Ordinal) == true ? "Архив не импортирован" : "Не удалось скачать",
        _ when job.Reason == DownloadReason.ConnectionLost => "Соединение потеряно",
        _ when job.Reason == DownloadReason.PeerQueued => int.TryParse(job.ErrorDetail, out var position)
            ? $"В очереди у пира · позиция {position}" : "В очереди у пира",
        _ when job.Source == SourceIds.Soulseek && job.Reason == DownloadReason.ChoiceRequired && job.ErrorDetail == "soulseek_peer_unavailable"
            => "Нужен ваш выбор · пир недоступен",
        DownloadState.Queued when job.Source == SourceIds.Soulseek && job.StopKind == StopKind.None => "Ждёт очереди",
        DownloadState.Failed when job is { RepairFileId: not null, Reason: DownloadReason.Unavailable } => "Источник недоступен",
        DownloadState.Failed when job is { IsReplacement: true, ErrorDetail: "source_changed" } => Reason(DownloadReason.TargetChanged),
        DownloadState.Publishing when job.IsReplacement => "Заменяем файл",
        DownloadState.Cancelled when job is { IsReplacement: true, Reason: not DownloadReason.None } => Reason(job.Reason),
        DownloadState.Imported when job.Reason == DownloadReason.AwaitingReview => AwaitingReview(job.ErrorDetail),
        DownloadState.Imported when job.Reason is DownloadReason.AlreadyThisCopy or DownloadReason.DifferentRecording
            or DownloadReason.ReviewReplaced or DownloadReason.ReviewKept or DownloadReason.QualityNotConfirmed
            or DownloadReason.AlbumWaiting => Reason(job.Reason),
        DownloadState.Failed when job.ErrorDetail == "album_format_mismatch" => "Формат трека отличается от формата альбома",
        _ when job is { Kind: DownloadKind.Discography, Discography: not null, State: DownloadState.Failed or DownloadState.Imported }
            && progress is { } result => $"Скачано {result.AlbumsDone} из {result.Albums}" +
                (result.NotFound > 0 ? $" · {result.NotFound} {(result.NotFound == 1 ? "не найден" : "не найдено")}" : ""),
        _ when job is { Kind: DownloadKind.Discography, Discography: not null, State: DownloadState.Downloading }
            && progress is { } batch => $"{batch.AlbumsDone}/{batch.Albums} {RuPlural.Album.Form(batch.Albums)} · {Tracks(batch)}",
        _ when job is { Kind: DownloadKind.Album, Discography.Handled: true } => "Убрано из ошибок",
        _ when job is { Kind: DownloadKind.Album, Discography: not null, Reason: DownloadReason.NoMatchingCopy } => "Нет источника",
        _ when job is { Kind: DownloadKind.Album, Discography: not null, Reason: DownloadReason.PartialAlbum }
            && progress is { } partial => job.Source == SourceIds.Soulseek ? $"Скачано {partial.Imported} из {partial.Total}" : $"{partial.Imported} из {partial.Total}",
        DownloadState.Queued when job.RunsAtNight => RecheckTexts.NextNight,
        DownloadState.Queued when job.StopKind == StopKind.SystemStopped => "Приостановлено системой, продолжится само",
        DownloadState.Queued or DownloadState.Downloading or DownloadState.Failed or DownloadState.Imported when job.Reason != DownloadReason.EmptyPlaylist && job.Link is { Available: int available, Total: int total } && available < total =>
            $"Частичный плейлист: {available} из {total} доступны",
        DownloadState.Queued => "В очереди",
        _ when job.Reason == DownloadReason.Live && job.ErrorDetail == "is_upcoming" => "Ссылка распознана, но премьера ещё не началась",
        _ when job.Source == "SoundCloud" && job.Reason is DownloadReason.Unavailable or DownloadReason.Private => SoundCloudRemoved,
        _ when job.Link is not null && job.Reason == DownloadReason.Unavailable => "Недоступно",
        _ when job.ParentId is not null && job.Reason == DownloadReason.Private => "Удалено или недоступно",
        DownloadState.Resolving when job.Kind == DownloadKind.Link => "Разбираем ссылку",
        DownloadState.Resolving => "Ищем источник",
        DownloadState.Downloading when progress is not null => Count(progress),
        DownloadState.Downloading => "Скачивается",
        DownloadState.Verifying => "Проверяем файл",
        DownloadState.Publishing => "Добавляем в коллекцию",
        DownloadState.Imported when job.Reason == DownloadReason.AlreadyInCollection => AlreadyCollected,
        DownloadState.Imported when progress is not null => "Готово · " + Count(progress),
        DownloadState.Imported => "Готово",
        DownloadState.Paused when job.StopKind == StopKind.UserStop => "Приостановлено",
        DownloadState.Paused => "На паузе",
        DownloadState.Cancelled => "Отменено",
        DownloadState.Failed when job.Reason == DownloadReason.PartialAlbum && progress is not null => "Скачано частично: " + Count(progress),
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
    public static string AwaitingReview(string? conflict) => Reason(DownloadReason.AwaitingReview) + ": " + conflict switch
    {
        FileSwapService.IsrcConflict => "другой ISRC",
        FileSwapService.RecordingConflict => "источник называет другую запись",
        _ => "нет уверенности, что запись та же",
    };

    /// <summary>
    /// What happened, for a wait or an error.
    /// </summary>
    /// <param name="reason">
    /// The reason.
    /// </param>
    /// <param name="source">
    /// The provider name, for «… недоступен из текущей сети».
    /// </param>
    /// <returns>
    /// The text.
    /// </returns>
    public static string Reason(DownloadReason reason, string? source = null) => reason switch
    {
        _ when source == SourceIds.Telegram => "Не удалось скачать",
        DownloadReason.Unavailable or DownloadReason.Private when source == "SoundCloud" => SoundCloudRemoved,
        DownloadReason.SourceDisabled when source == SourceIds.Soulseek => "Soulseek выключен",
        DownloadReason.PeerQueued => "В очереди у пира",
        DownloadReason.PeerUnavailable => "Пир недоступен",
        DownloadReason.ConnectionLost => "Соединение потеряно",
        DownloadReason.SourceDisabled when source == "SoundCloud" => "Источник SoundCloud выключен",
        DownloadReason.SubscriptionOnly => "Только по подписке " + SourceLabel(source is null or "" ? "SoundCloud" : source),
        DownloadReason.RegionRestricted => "Недоступен в вашем регионе",
        DownloadReason.WifiRequired => "Ждёт Wi-Fi",
        DownloadReason.NoNetwork when source is SourceIds.Bandcamp or SourceIds.Soulseek => "Ждёт сети",
        DownloadReason.NoNetwork => "Нет сети",
        DownloadReason.LowSpace => "Мало места",
        DownloadReason.RecheckMismatch => RecheckTexts.Mismatch,
        DownloadReason.SignInRequired => "Нужен вход",
        DownloadReason.FileAccessRequired => "Нужен доступ к файлам",
        DownloadReason.ChoiceRequired => "Нужен ваш выбор",
        DownloadReason.ScheduleRefused => "Система не дала запустить загрузку",
        DownloadReason.Blocked => SourceLabel(source) + " недоступен из текущей сети. Попробуйте позже или выберите другой источник.",
        DownloadReason.Unavailable => "Удалено или скрыто владельцем",
        DownloadReason.Protected => "Защищено, скачать нельзя",
        DownloadReason.ExtractorBroken => "Загрузчик не справился с источником. Обновите yt-dlp.",
        DownloadReason.VerificationFailed => "Файл не прошёл проверку",
        DownloadReason.CheckInterrupted => "Проверка прервалась: приложение закрылось",
        DownloadReason.PartialAlbum => "Скачано частично",
        DownloadReason.Lost => "Файл потерян при импорте",
        DownloadReason.NoMatchingCopy => "Подходящей копии нет",
        DownloadReason.AlreadyInCollection => AlreadyCollected,
        DownloadReason.SourceDisabled when source == SourceIds.Bandcamp => "Источник Bandcamp выключен",
        DownloadReason.SourceDisabled => "Источник YouTube выключен",
        DownloadReason.PurchaseRequired => "Только при покупке на Bandcamp",
        DownloadReason.ResponseBroken when source == SourceIds.Bandcamp => OnlineSearchTexts.BandcampBroken,
        DownloadReason.ResponseBroken => "Не удалось прочитать ответ источника. Попробуйте позже или обновите приложение",
        DownloadReason.Channel => "Скачать канал по ссылке нельзя",
        DownloadReason.Unsupported => "Ссылка не поддерживается",
        DownloadReason.Bandcamp => "Найдите трек или альбом в Bandcamp через «Найти и скачать»",
        DownloadReason.EmptyPlaylist => "Ни один элемент плейлиста не доступен",
        DownloadReason.AgeRestricted => "Недоступно: ограничено по возрасту",
        DownloadReason.Private => "Недоступно: удалено или приватно",
        DownloadReason.Live => "Ссылка распознана, но это идущая трансляция",
        DownloadReason.NoAudio => "Ссылка распознана, но аудио по ней нет",
        DownloadReason.MuxedOnly => "Ссылка распознана, но отдельной аудиодорожки нет",
        DownloadReason.DrcOnly => "Нет обычного аудиопотока",
        DownloadReason.TargetChanged => "Файл трека изменился",
        DownloadReason.TargetRemoved => "Трек удалён",
        DownloadReason.TargetRevoked => "Замена отозвана",
        DownloadReason.AlreadyThisCopy => "Уже эта копия",
        DownloadReason.AwaitingReview => "Ждёт проверки",
        DownloadReason.DifferentRecording => "Другая запись, замены нет",
        DownloadReason.ReviewReplaced => "Заменено",
        DownloadReason.ReviewKept => "Оставлен прежний файл",
        DownloadReason.QualityNotConfirmed => "Качество не подтвердилось",
        DownloadReason.AlbumWaiting => "Ждёт остальные треки альбома",
        DownloadReason.FormatUnsupported => "Ссылка распознана, но этот формат не скачивается",
        DownloadReason.Other => "Не удалось скачать. Попробуйте ещё раз.",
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
        parts.Add(total is > 0 ? Megabytes(done) + " / " + RuSize.Format(total.Value) : Megabytes(done) + " МБ");
        if (speed is > 0)
        {
            parts.Add(RuSize.Format(speed.Value) + "/с");
        }

        if (total is > 0 && speed is > 0)
        {
            var seconds = Math.Max(1, (total.Value - done) / speed.Value);
            parts.Add("~" + (seconds < 60 ? seconds.ToString(CultureInfo.InvariantCulture) + " с" : RuDuration.Total(TimeSpan.FromSeconds(seconds))));
        }
        else if (total is null or <= 0)
        {
            parts.Add("размер неизвестен");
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
        ? "Отменить загрузку дискографии?"
        : "Отменить загрузку альбома?";

    /// <summary>
    /// How many tracks a cancel stops: «Не скачано 7 треков».
    /// </summary>
    /// <param name="tracks">
    /// Unfinished tracks.
    /// </param>
    /// <returns>
    /// The text.
    /// </returns>
    public static string NotDownloaded(int tracks) => (tracks % 10 == 1 && tracks % 100 != 11 ? "Не скачан " : "Не скачано ") + RuPlural.Track.Count(tracks);

    /// <summary>
    /// The name of the tab TalkBack reads: «Загрузки, 3 активных».
    /// </summary>
    /// <param name="title">
    /// The title of the tab.
    /// </param>
    /// <param name="active">
    /// Unfinished track jobs.
    /// </param>
    /// <returns>
    /// The name, or the title when nothing is active.
    /// </returns>
    public static string TabBadge(string title, int active) =>
        active > 0 ? title + ", " + RuNumber.Format(active) + " " + (active % 10 == 1 && active % 100 != 11 ? "активная" : "активных") : title;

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
                "„" + after.Title + "“: " + Status(after),
            DownloadState.Imported => "„" + after.Title + "“: готово",
            DownloadState.Failed => "„" + after.Title + "“: ошибка. " + Reason(after.Reason, after.Source),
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
            DownloadKind.Album when job.Link?.Type == LinkType.Playlist => "Плейлист",
            DownloadKind.Album => "Альбом",
            DownloadKind.Discography => "Дискография",
            DownloadKind.Link => "Ссылка",
            _ => "Трек",
        };
        var status = job.Reason == DownloadReason.PeerQueued ? "в очереди у пира"
            : job.State == DownloadState.Downloading && job.Reason == DownloadReason.None && progress is null
                ? "скачивается" : Status(job, progress).TrimEnd('.');
        var prefix = job.RepairFileId is not null ? "Исправление файла, "
            : IsBetterCopy(job) ? BetterCopyFor + (job.Artist is { Length: > 0 } artist ? artist + " - " : "") + job.Title + ", "
            : "";
        return prefix + kind + " „" + job.Title + "“, " + status;
    }

    /// <summary>
    /// The text of the notification of the executor: «Дискография Radiohead: 6/9 альбомов · 71/112 треков» or
    /// «Скачивается „…“ · 45 %».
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
                    return "Дискография " + (root.Artist ?? root.Title) + ": " + progress.AlbumsDone + "/" + progress.Albums + " "
                        + RuPlural.Album.Form(progress.Albums) + " · " + Tracks(progress);
                case DownloadKind.Track:
                    var percent = Percent(root.BytesDone, root.BytesTotal);
                    return "Скачивается „" + root.Title + "“" + (percent.Length > 0 ? " · " + percent : "");
                default:
                    return "„" + root.Title + "“: " + Tracks(progress);
            }
        }

        var all = roots.SelectMany(TracksOf).ToList();
        var sum = DownloadAggregation.ProgressOf(all);
        return "Загрузки: " + Tracks(sum);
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
        progress.Imported + "/" + progress.Total + " " + RuPlural.Track.Form(progress.Total);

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
            "Код: " + (job.ErrorDetail is { Length: > 0 } code ? "ACQ-" + job.Reason + "/" + code : "ACQ-" + job.Reason),
            "Версия yt-dlp: " + (job.EngineVersion ?? "нет"),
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
        "queued" => "В очереди",
        "resolving" => "Ищем источник",
        "downloading" => "Скачивается",
        "verifying" => "Проверяем файл",
        "container_index_retry" => "Скачиваем файл заново",
        "publishing" => "Добавляем в коллекцию",
        "imported" => "Готово",
        "paused" => "На паузе",
        "waiting_for_network" => "Ждёт сеть",
        "waiting_for_user" => "Ждёт действия",
        "failed" => "Ошибка",
        "cancelled" => "Отменено",
        _ => state,
    };

    private static string Megabytes(long bytes)
    {
        var value = Math.Round(bytes / 1_000_000m, bytes < 10_000_000 ? 1 : bytes < 100_000_000 ? 1 : 0, MidpointRounding.AwayFromZero);
        return RuNumber.Format(value);
    }
}

/// <summary>
/// Trim-safe JSON of the stage times.
/// </summary>
[System.Text.Json.Serialization.JsonSerializable(typeof(Dictionary<string, long>))]
internal sealed partial class DownloadTextJson : System.Text.Json.Serialization.JsonSerializerContext;
