using PocketMusic.Core.Acquisition;
using PocketMusic.Core.Playback;
using PocketMusic.Core.Search.Online;
using PocketMusic.Core.Sources;

namespace PocketMusic.Search;

/// <summary>
/// Interface texts of the mode «Найти и скачать».
/// </summary>
public static class OnlineSearchTexts
{
    internal static string? WishlistNotice(WishlistOutcome outcome) => outcome switch
    {
        WishlistOutcome.NoSpace => "Не хватает места",
        WishlistOutcome.NoSource => WishlistNoSource,
        WishlistOutcome.Unavailable => Unreachable,
        WishlistOutcome.NeedsChoice => WishlistNeedsChoice,
        _ => null,
    };

    /// <summary>
    /// The first segment of the mode switch.
    /// </summary>
    public const string ModeCollection = "Коллекция";

    /// <summary>
    /// The second segment of the mode switch.
    /// </summary>
    public const string ModeFindAndDownload = "Найти и скачать";

    /// <summary>
    /// Accessible name of the mode switch.
    /// </summary>
    public const string ModeName = "Где искать";

    /// <summary>
    /// Placeholder of the field in the mode «Найти и скачать».
    /// </summary>
    public const string Placeholder = "Что найти в сети";

    /// <summary>
    /// Accessible name of the field in the mode «Найти и скачать».
    /// </summary>
    public const string FieldName = "Поиск в сети";

    /// <summary>
    /// The hint of an empty field or a text that is not sent yet.
    /// </summary>
    public const string Hint = "Введите от 3 символов или нажмите «Найти»";

    /// <summary>
    /// The button that sends the text.
    /// </summary>
    public const string Find = "Найти";

    /// <summary>
    /// The line under results while a source is still answering.
    /// </summary>
    public const string SearchingMore = "Ищем ещё";

    /// <summary>
    /// The state of a search that is running without results yet.
    /// </summary>
    public const string Searching = "Ищем в YouTube Music…";
    internal const string SearchingSources = "Ищем в источниках…";

    /// <summary>
    /// The title of a search without results.
    /// </summary>
    public const string NothingFoundTitle = "Ничего не найдено";

    /// <summary>
    /// The text of a search without results.
    /// </summary>
    public const string NothingFoundText = "Измените запрос";

    /// <summary>
    /// The title of the state without network.
    /// </summary>
    public const string NoNetworkTitle = "Нет сети";

    /// <summary>
    /// The text of the state without network.
    /// </summary>
    public const string NoNetworkText = "Коллекция доступна без сети";

    /// <summary>
    /// The source status when it is blocked or does not answer.
    /// </summary>
    public const string Unreachable = "YouTube Music недоступен из текущей сети";

    /// <summary>
    /// The source status when the owner switched it off.
    /// </summary>
    public const string Disabled = "YouTube Music выключен в настройках";

    /// <summary>
    /// The source status when the answer could not be read.
    /// </summary>
    public const string Broken = "YouTube Music ответил непонятно";

    /// <summary>
    /// The button that repeats the search.
    /// </summary>
    public const string Retry = "Повторить";

    /// <summary>
    /// The button that opens settings of sources.
    /// </summary>
    public const string OpenSettings = "Настройки";

    /// <summary>
    /// The button of an empty collection search.
    /// </summary>
    public const string FindInNetworkButton = "Найти в сети";

    /// <summary>
    /// The action «Скачать».
    /// </summary>
    public const string Download = "Скачать";

    /// <summary>
    /// The action «Послушать фрагмент».
    /// </summary>
    public const string Preview = "Послушать фрагмент";

    /// <summary>
    /// The action «В список желаний».
    /// </summary>
    public const string AddToWishlist = "В список желаний";

    /// <summary>
    /// The action that opens the artist.
    /// </summary>
    public const string ToArtist = "К исполнителю";

    /// <summary>
    /// The action that downloads the whole album.
    /// </summary>
    public const string DownloadAlbum = "Скачать альбом";

    /// <summary>
    /// The title of the sheet of other copies.
    /// </summary>
    public const string OtherCopiesTitle = "Другие копии";

    /// <summary>
    /// The mark of a card that has a better copy than the shown one.
    /// </summary>
    public const string BetterCopy = "Есть копия лучше";

    /// <summary>
    /// The mark of a copy whose length was not checked.
    /// </summary>
    public const string DurationUnchecked = "длительность не проверена";

    /// <summary>
    /// The text of an item that is already in the collection.
    /// </summary>
    public const string Owned = "есть";

    /// <summary>
    /// The name of the source on a card.
    /// </summary>
    public const string SourceName = "YouTube Music";

    internal const string BandcampPurchase = "Только при покупке на Bandcamp";
    internal const string OpenBandcamp = "Открыть на Bandcamp";
    internal const string OpenInSource = "Открыть в источнике";
    internal const string BandcampFree = "Бесплатно на Bandcamp: скачайте архив в нужном формате в браузере и поделитесь им с PocketMusic";
    internal const string BandcampLimited = "Bandcamp ограничил прослушивание этого релиза";
    internal const string BandcampPageMissing = "Страница Bandcamp не найдена";
    internal const string BandcampPageMoved = "Она удалена или переименована";
    internal const string BackToSearch = "Назад к поиску";
    internal const string SourcesDidNotRespond = "Источники не ответили";
    internal const string SourcesFailed = "Поиск в источниках не удался";
    internal const string BandcampUnreachable = "Bandcamp не ответил";
    internal const string BandcampBlocked = "Bandcamp недоступен из текущей сети. Попробуйте позже или выберите другой источник";
    internal const string BandcampBroken = "Bandcamp: не удалось прочитать ответ. Попробуйте позже или обновите приложение";
    internal static string SourceLabel(string source) => source == "YouTubeMusic" ? SourceName : source;

    /// <summary>
    /// The caption of a copy that is a song of the source or of an official channel.
    /// </summary>
    public const string Official = "официальный";

    /// <summary>
    /// The caption of a copy that is a reupload or a video.
    /// </summary>
    public const string Reupload = "перезаливка или видео";

    /// <summary>
    /// The compact label of a reupload or a video after the title.
    /// </summary>
    public const string ReuploadLabel = "перезаливка";

    /// <summary>
    /// The status of a source that does not answer, in the line of the sources.
    /// </summary>
    public const string StatusUnreachable = "недоступен";

    /// <summary>
    /// The status of a source that the owner switched off, in the line of the sources.
    /// </summary>
    public const string StatusDisabled = "выключен";

    /// <summary>
    /// The status of a source whose answer could not be read, in the line of the sources.
    /// </summary>
    public const string StatusBroken = "ответил непонятно";

    /// <summary>
    /// The status of a source that is still answering, in the line of the sources.
    /// </summary>
    public const string StatusSearching = "ищет";

    /// <summary>
    /// The status of a source that the network blocks, in the line of the sources.
    /// </summary>
    public const string StatusBlocked = "недоступен из текущей сети";

    /// <summary>
    /// The status of a source that did not answer in its time, in the line of the sources.
    /// </summary>
    public const string StatusNoAnswer = "не ответил";

    /// <summary>
    /// The action that searches the network for the artist by the name when the copy has no page of the artist.
    /// </summary>
    public const string FindArtist = "Найти исполнителя";

    /// <summary>
    /// The mark of an artist that is in the collection.
    /// </summary>
    public const string OwnedArtist = "в коллекции";

    /// <summary>
    /// The mark of an album track that is missing.
    /// </summary>
    public const string Missing = "нет";

    /// <summary>
    /// The heading of the discography on the page of an artist.
    /// </summary>
    public const string Discography = "Дискография";

    /// <summary>
    /// The text under a card while the preview is being prepared.
    /// </summary>
    public const string PreparingPreview = "Готовим фрагмент…";

    /// <summary>
    /// The snackbar when a preview cannot be played.
    /// </summary>
    public const string PreviewUnavailable = "Фрагмент недоступен";

    /// <summary>
    /// The badge of the mini-player and the player in preview.
    /// </summary>
    public const string PreviewBadge = "ПРЕВЬЮ";

    /// <summary>
    /// The button that closes a preview.
    /// </summary>
    public const string ClosePreview = "Закрыть превью";

    /// <summary>
    /// The snackbar after «В список желаний».
    /// </summary>
    public const string AddedToWishlist = "Добавлено в список желаний";

    /// <summary>
    /// The snackbar when the item is already in the wishlist.
    /// </summary>
    public const string AlreadyInWishlist = "Уже в списке желаний";

    /// <summary>
    /// The action of a snackbar that opens a list.
    /// </summary>
    public const string Open = "Открыть";

    /// <summary>
    /// The snackbar after «Скачать».
    /// </summary>
    public const string DownloadStarted = "Загрузка началась";

    /// <summary>
    /// The album has no track that a copy fits.
    /// </summary>
    public const string AlbumNothingFits = "Подходящих копий треков альбома не нашлось";

    /// <summary>
    /// The album started, and some of its tracks were left out.
    /// </summary>
    /// <param name="skipped">
    /// The number of tracks that no copy fits.
    /// </param>
    /// <returns>
    /// The text.
    /// </returns>
    public static string AlbumStartedWithSkipped(int skipped) => $"Загрузка началась, без треков: {skipped}";

    /// <summary>
    /// The snackbar when the track is already in the collection.
    /// </summary>
    public const string AlreadyOwned = "Этот трек уже в коллекции";

    /// <summary>
    /// The snackbar when the app cannot download from the source of the copy yet.
    /// </summary>
    /// <param name="source">
    /// The source.
    /// </param>
    /// <returns>
    /// The text.
    /// </returns>
    public static string NoDownloader(string source) => $"Скачивание из {source} пока недоступно. Выберите другую копию";

    /// <summary>
    /// The snackbar when the source is off.
    /// </summary>
    public const string SourceOff = "Источник выключен. Включите его в настройках загрузки";

    /// <summary>
    /// The wishlist segment: the action that finds a copy and downloads it.
    /// </summary>
    public const string WishlistDownload = "Скачать";

    /// <summary>
    /// The wishlist segment: the action that removes an item.
    /// </summary>
    public const string WishlistRemove = "Убрать";

    /// <summary>
    /// The snackbar when no copy was found for a wishlist item.
    /// </summary>
    public const string WishlistNoSource = "Подходящая копия не найдена";

    /// <summary>
    /// The snackbar when the choice of a copy is needed.
    /// </summary>
    public const string WishlistNeedsChoice = "Нужен ваш выбор: откройте загрузки";

    /// <summary>
    /// The accessible name of the menu button of a row.
    /// </summary>
    public const string Actions = "Действия";

    /// <summary>
    /// The label of a section of artists.
    /// </summary>
    public const string Artists = "Исполнители";

    /// <summary>
    /// The label of a section of albums.
    /// </summary>
    public const string Albums = "Альбомы";

    /// <summary>
    /// The label of a section of tracks.
    /// </summary>
    public const string Tracks = "Треки";

    /// <summary>
    /// The text for a search with the button «Найти „…“ в сети».
    /// </summary>
    /// <param name="query">
    /// The query.
    /// </param>
    /// <returns>
    /// The label.
    /// </returns>
    public static string FindInNetwork(string query) => $"Найти «{query}» в сети";

    /// <summary>
    /// Gets the caption of the number of other copies of a card.
    /// </summary>
    /// <param name="count">
    /// The number of alternatives.
    /// </param>
    /// <returns>
    /// «Другие копии (N)».
    /// </returns>
    public static string CopiesCaption(int count) => $"{OtherCopiesTitle} ({count})";

    /// <summary>
    /// Gets the caption of the officiality of a copy.
    /// </summary>
    /// <param name="officiality">
    /// The officiality of the source.
    /// </param>
    /// <returns>
    /// The caption.
    /// </returns>
    public static string OfficialityCaption(double officiality) => officiality >= 0.8 ? Official : officiality >= 0.7 ? ArtistAccount : Reupload;

    /// <summary>
    /// Gets the line of the sheet of a SoundCloud album or playlist: the source, the kind, the account and how many tracks it has.
    /// </summary>
    /// <param name="set">
    /// The album or playlist.
    /// </param>
    /// <returns>
    /// «SoundCloud · Плейлист · Patros15 · 12 треков».
    /// </returns>
    public static string SetLine(RawResult set) => string.Join(" · ", new[]
    {
        "SoundCloud", ReleaseKind(set.ReleaseType), set.Artists.FirstOrDefault() ?? "",
        set.TrackCount is > 0 and var count ? Core.Text.RuPlural.Track.Count(count) : "",
    }.Where(p => p.Length > 0));

    /// <summary>
    /// Gets the spoken officiality of a copy of a source: SoundCloud has no videos, so its copy of another account is a reupload.
    /// </summary>
    /// <param name="officiality">
    /// The officiality.
    /// </param>
    /// <param name="source">
    /// The source of the copy.
    /// </param>
    /// <returns>
    /// The text.
    /// </returns>
    public static string OfficialityCaption(double officiality, string source) =>
        source == "SoundCloud" && officiality < 0.7 ? ReuploadLabel : OfficialityCaption(officiality);

    /// <summary>
    /// Gets the compact label of the officiality of a copy, shown after the title.
    /// </summary>
    /// <param name="officiality">
    /// The officiality of the source.
    /// </param>
    /// <returns>
    /// The label.
    /// </returns>
    public static string OfficialityLabel(double officiality) => officiality >= 0.8 ? Official : officiality >= 0.7 ? ArtistAccount : ReuploadLabel;

    /// <summary>
    /// The label of a copy uploaded by the account of the artist (SoundCloud).
    /// </summary>
    public const string ArtistAccount = "аккаунт исполнителя";

    /// <summary>
    /// The reason of a copy that only a subscription of SoundCloud plays.
    /// </summary>
    public const string SubscriptionOnly = "Только по подписке SoundCloud";

    /// <summary>
    /// The reason of a copy that the region does not get.
    /// </summary>
    public const string RegionRestricted = "Недоступен в вашем регионе";

    /// <summary>
    /// The hint of a SoundCloud track whose uploader allowed the download of the original.
    /// </summary>
    public const string OriginalOnSite = "Оригинал автора есть на сайте SoundCloud (нужен вход)";

    /// <summary>
    /// The action that opens the page of a SoundCloud copy in the browser.
    /// </summary>
    public const string OpenInSoundCloud = "Открыть в SoundCloud";

    /// <summary>
    /// The action that opens the account of a SoundCloud copy.
    /// </summary>
    public const string ToAccount = "К аккаунту SoundCloud";

    /// <summary>
    /// The action that downloads a SoundCloud playlist.
    /// </summary>
    public const string DownloadPlaylist = "Скачать плейлист";

    /// <summary>
    /// Gets the reason why a copy cannot be had, or <see langword="null"/>.
    /// </summary>
    /// <param name="restriction">
    /// The restriction of the copy.
    /// </param>
    /// <returns>
    /// «Только по подписке SoundCloud», «Недоступен в вашем регионе» or <see langword="null"/>.
    /// </returns>
    public static string? RestrictionText(SourceRestriction restriction) => restriction switch
    {
        SourceRestriction.SubscriptionOnly => SubscriptionOnly,
        SourceRestriction.Region => RegionRestricted,
        _ => null,
    };

    /// <summary>
    /// Gets the name of a source for the rows: «YouTube Music», «SoundCloud».
    /// </summary>
    /// <param name="source">
    /// The ID of the source in references.
    /// </param>
    /// <returns>
    /// The name.
    /// </returns>
    public static string SourceNameOf(string source) => SourceLabel(source);

    /// <summary>
    /// Gets the kind of a release in Russian.
    /// </summary>
    /// <param name="releaseType">
    /// The kind as the source gives it: «Album», «Single», «EP».
    /// </param>
    /// <returns>
    /// «Альбом», «Сингл», «EP»; an unknown kind as it is.
    /// </returns>
    public static string ReleaseKind(string? releaseType) => releaseType?.Trim().ToUpperInvariant() switch
    {
        "ALBUM" => "Альбом",
        "SINGLE" => "Сингл",
        "EP" => "EP",
        "PLAYLIST" => "Плейлист",
        "COMPILATION" => "Сборник",
        null or "" => "",
        _ => releaseType!,
    };

    /// <summary>
    /// Gets the status of a source for the line of the sources: «YouTube Music · 24».
    /// </summary>
    /// <param name="state">
    /// The state.
    /// </param>
    /// <returns>
    /// The text.
    /// </returns>
    public static string StatusLine(SourceState state)
    {
        // A query the Soulseek server does not search by says so as a whole line; Soulseek collects for minutes, so while it searches its
        // line says that more may come.
        if (state.Failure == SourceFailure.ExcludedPhrase)
            return SoulseekExcluded;
        if (state.Name == SourceIds.Telegram && TelegramStatus(state) is { } telegram)
            return $"{state.Name} · {telegram}";

        return $"{state.Name} · " + state.Status switch
        {
            SourceStatus.Searching when state.Id == SourceIds.Soulseek => SearchingMore,
            SourceStatus.Searching => StatusSearching,
            SourceStatus.Done when state.Found == 0 => StatusNothing,
            SourceStatus.Failed => state.Failure switch
            {
                SourceFailure.Disabled => StatusDisabled,
                SourceFailure.SignInRequired => StatusSignIn,
                SourceFailure.ConnectionLost => StatusConnectionLost,
                SourceFailure.Unreachable when state.Name == SourceIds.Bandcamp => "не ответил",
                SourceFailure.Broken when state.Name == SourceIds.Bandcamp => StatusUnreachable,
                SourceFailure.Broken => StatusBroken,
                SourceFailure.Blocked => StatusBlocked,
                SourceFailure.NoAnswer => StatusNoAnswer,
                _ => StatusUnreachable,
            },
            _ => state.Found.ToString(System.Globalization.CultureInfo.InvariantCulture),
        };
    }

    // Telegram: «Выберите каналы» without selected channels, «Пауза · ещё 9 мин» during a wait, «Источник недоступен» after 8 s.
    private static string? TelegramStatus(SourceState state) => state.Status switch
    {
        SourceStatus.Failed => state.Failure switch
        {
            SourceFailure.NeedsChannels => Texts.TelegramTexts.ChooseChannels,
            SourceFailure.Paused => state.Wait is { } wait ? Texts.TelegramTexts.Pause(wait) : "Пауза",
            SourceFailure.Unreachable or SourceFailure.NoAnswer => Texts.TelegramTexts.SourceUnavailable,
            _ => null,
        },
        _ => null,
    };

    /// <summary>
    /// Gets the note of a source that gave a part of its results: «Telegram: показана часть результатов».
    /// </summary>
    /// <param name="state">
    /// The state.
    /// </param>
    /// <returns>
    /// The note, or <see langword="null"/> when the source gave all it has.
    /// </returns>
    public static string? PartialNote(SourceState state) => state.Partial ? $"{state.Name}: {Texts.TelegramTexts.Partial}" : null;

    /// <summary>
    /// The line of Soulseek when its server does not search by a phrase of the query.
    /// </summary>
    public const string SoulseekExcluded = "Soulseek не ищет по этому запросу";

    /// <summary>
    /// The state of a source whose connection broke during the search.
    /// </summary>
    public const string StatusConnectionLost = "соединение потеряно";

    /// <summary>
    /// Gets the title of the screen when a search found nothing because a source failed: the source by its name.
    /// </summary>
    /// <param name="state">
    /// The failed source.
    /// </param>
    /// <returns>
    /// «SoundCloud недоступен из текущей сети», «YouTube Music выключен в настройках»…
    /// </returns>
    public static string FailureTitle(SourceState state) => state.Failure switch
    {
        SourceFailure.NeedsChannels => Texts.TelegramTexts.ChooseChannels,
        SourceFailure.Paused => state.Wait is { } wait ? Texts.TelegramTexts.Asked(wait) : "Telegram попросил подождать",
        SourceFailure.ExcludedPhrase => SoulseekExcluded,
        SourceFailure.ConnectionLost => $"{state.Name}: соединение потеряно",
        SourceFailure.Disabled => $"{state.Name} выключен в настройках",
        SourceFailure.SignInRequired => $"{state.Name}: нужен вход",
        SourceFailure.Broken => $"{state.Name} ответил непонятно",
        SourceFailure.SiteChanged => $"{state.Name} изменил сайт",
        SourceFailure.NoAnswer => $"{state.Name} не ответил",
        _ => $"{state.Name} недоступен из текущей сети",
    };

    /// <summary>
    /// Gets the caption of the known quality of a copy.
    /// </summary>
    /// <param name="format">
    /// The format, when the source told it.
    /// </param>
    /// <returns>
    /// «Opus 160», or an empty string when the quality is not known.
    /// </returns>
    public static string QualityCaption(AudioFormat? format) => format is null ? ""
        : Core.Acquisition.YtDlpProtocol.QualityLabel(format.Codec, format.BitrateKbps) ?? "";

    /// <summary>
    /// Gets the line of a source under the results.
    /// </summary>
    /// <param name="state">
    /// The state.
    /// </param>
    /// <returns>
    /// The text, or an empty string when the source needs no line: a source that is still answering is told in the line of the sources
    /// on top of the results.
    /// </returns>
    public static string SourceLine(SourceState state) => state.Status switch
    {
        SourceStatus.Failed => state.Failure switch
        {
            { } failure when state.Name == SourceIds.Bandcamp => BandcampFailure(failure),
            SourceFailure.ExcludedPhrase => "Soulseek не ищет по этому запросу",
            SourceFailure.ConnectionLost => "Соединение потеряно",
            SourceFailure.Disabled => $"{state.Name} выключен в настройках",
            SourceFailure.SignInRequired => $"{state.Name}: нужен вход. Войдите в настройках источников",
            SourceFailure.Broken => $"{state.Name} ответил непонятно",
            SourceFailure.SiteChanged => $"{state.Name} изменил сайт. Попробуйте позже или обновите приложение",
            SourceFailure.Blocked => $"{state.Name} недоступен из текущей сети. Попробуйте позже или выберите другой источник",
            // A source that did not answer in its time is told in the line of the sources only, not over the results.
            SourceFailure.NoAnswer => "",
            _ => $"{state.Name} недоступен из текущей сети",
        },
        _ => "",
    };

    internal static string BandcampFailure(SourceFailure failure) => failure switch
    {
        SourceFailure.Blocked => BandcampBlocked,
        SourceFailure.Broken => BandcampBroken,
        SourceFailure.Disabled => Disabled,
        _ => BandcampUnreachable,
    };

    /// <summary>
    /// Gets the badge text of a version.
    /// </summary>
    /// <param name="version">
    /// The version flags of a copy.
    /// </param>
    /// <returns>
    /// Up to three short labels.
    /// </returns>
    public static IReadOnlyList<string> Badges(Core.Search.Matching.RecordingVersion version) => VersionLabels.Of(version).Take(3).ToList();

    /// <summary>
    /// Gets the phrase for TalkBack of the version.
    /// </summary>
    /// <param name="label">
    /// The badge.
    /// </param>
    /// <returns>
    /// The spoken form.
    /// </returns>
    public static string Spoken(string label) => label switch
    {
        "LIVE" => "концертная запись",
        "REMIX" => "ремикс",
        "COVER" => "кавер",
        "ACOUSTIC" => "акустическая версия",
        "REMASTER" => "ремастер",
        "INSTRUMENTAL" => "инструментальная версия",
        "KARAOKE" => "караоке",
        "SPED UP" => "ускоренная версия",
        "EXTENDED" => "расширенная версия",
        "RADIO EDIT" => "радио-версия",
        "TRIBUTE" => "трибьют",
        "LULLABY" => "колыбельная",
        "PIANO" => "фортепианная версия",
        "ACAPELLA" => "акапелла",
        "DEMO" => "демо",
        _ => label.ToLowerInvariant(),
    };

    /// <summary>
    /// Gets the name of a track card for TalkBack.
    /// </summary>
    /// <param name="card">
    /// The card.
    /// </param>
    /// <returns>
    /// The phrase.
    /// </returns>
    public static string SpeakTrack(TrackCard card)
    {
        var parts = new List<string> { card.Primary.Title, card.Primary.Artists.FirstOrDefault() ?? "", SourceNameOf(card.Primary.Raw.Source),
            OfficialityCaption(card.Primary.Raw.Officiality, card.Primary.Raw.Source), RestrictionText(card.Primary.Raw.Restriction) ?? "" };
        if (QualityCaption(card.Primary.Raw.Format) is { Length: > 0 } quality)
            parts.Add(quality);
        if (card.Primary.MatchesMusicLink)
            parts.Add(MusicLinkTexts.Match);
        parts.AddRange(Badges(card.Version).Select(Spoken));
        if (card.Primary.Raw.StreamAvailable == false)
            parts.Add(BandcampPurchase);
        if (card.Owned.State != OwnedState.No)
            parts.Add(Owned);
        if (!card.DurationChecked)
            parts.Add(DurationUnchecked);
        if (card.Primary.DurationDiffers)
            parts.Add(DurationDiffers);
        if (card.HasBetterCopy)
            parts.Add(BetterCopyLabel(card.BetterReason));
        if (card.Alternatives.Count > 0)
            parts.Add(CopiesCaption(card.Alternatives.Count));
        return string.Join(", ", parts.Where(p => p.Length > 0));
    }

    /// <summary>
    /// Gets the line of the album mark.
    /// </summary>
    /// <param name="mark">
    /// The mark.
    /// </param>
    /// <returns>
    /// «есть», «7 из 10» or an empty string.
    /// </returns>
    public static string OwnedLine(OwnedMark mark) => mark.State switch
    {
        OwnedState.Partial => $"{mark.Have} из {mark.Total}",
        OwnedState.No => "",
        _ => Owned,
    };

    /// <summary>
    /// Gets the line of the copy list.
    /// </summary>
    /// <param name="copy">
    /// The copy.
    /// </param>
    /// <returns>
    /// The title and the source.
    /// </returns>
    public static string CopyLine(NormalizedCopy copy)
    {
        if (copy.Raw.Soulseek is { } soulseek)
            return $"{copy.Title} · {SoulseekResultDetails.Info(soulseek)}";
        var duration = copy.Raw.DurationMs is { } ms ? TimeSpan.FromMilliseconds(ms).ToString(ms >= 3_600_000 ? @"h\:mm\:ss" : @"m\:ss") : DurationUnchecked;
        return $"{copy.Title} · {string.Join(", ", copy.Artists)} · {duration} · {OfficialityCaption(copy.Raw.Officiality)}";
    }

    /// <summary>
    /// Gets the facts of a copy in «Другие копии»: the source, the format, the size, the duration and, for a peer, its slot or queue.
    /// </summary>
    /// <param name="copy">
    /// The copy.
    /// </param>
    /// <returns>
    /// «Soulseek · MP3 320 · 8,1 МБ · 3:45 · свободный слот».
    /// </returns>
    public static string CopyFacts(NormalizedCopy copy)
    {
        var duration = copy.Raw.DurationMs is { } ms ? TimeSpan.FromMilliseconds(ms).ToString(ms >= 3_600_000 ? @"h\:mm\:ss" : @"m\:ss") : DurationUnchecked;
        var peer = copy.Raw.Peer is { } state ? state.FreeSlot ? FreeSlot : Queue(state.QueueLength) : "";
        return string.Join(" · ", new[]
        {
            SourceLabel(copy.Raw.Source), QualityCaption(copy.Raw.Format), copy.Raw.SizeBytes is { } size ? Core.Text.RuSize.Format(size) : "", duration, peer,
            copy.DurationDiffers ? DurationDiffers : "",
        }.Where(p => p.Length > 0));
    }

    /// <summary>
    /// Gets the place of a download in the queue of a peer: «очередь 40».
    /// </summary>
    /// <param name="length">
    /// The number of downloads that wait at the peer.
    /// </param>
    /// <returns>
    /// The text.
    /// </returns>
    public static string Queue(int length) => "очередь " + length.ToString(System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>
    /// Gets the speed of a peer: «скорость 450 КБ/с».
    /// </summary>
    /// <param name="kbps">
    /// The speed in KB/s.
    /// </param>
    /// <returns>
    /// The text.
    /// </returns>
    public static string Speed(double kbps) => "скорость " + Math.Round(kbps).ToString(System.Globalization.CultureInfo.InvariantCulture) + " КБ/с";

    /// <summary>
    /// Gets the label «Есть копия лучше» with its reason.
    /// </summary>
    /// <param name="reason">
    /// Why the copy is better.
    /// </param>
    /// <returns>
    /// «Есть копия лучше: официальнее», «Есть копия лучше: качество выше».
    /// </returns>
    public static string BetterCopyLabel(Core.Search.Matching.BetterCopyReason reason) => reason switch
    {
        Core.Search.Matching.BetterCopyReason.Officiality => BetterCopy + ": " + MoreOfficial,
        Core.Search.Matching.BetterCopyReason.Quality => BetterCopy + ": " + HigherQuality,
        _ => BetterCopy,
    };

    /// <summary>
    /// Gets the badge of the mini player in a preview.
    /// </summary>
    /// <param name="otherSource">
    /// The source of the fragment when it is of another copy than the one the card shows, or <see langword="null"/>.
    /// </param>
    /// <returns>
    /// «ПРЕВЬЮ» or «ПРЕВЬЮ · YouTube Music».
    /// </returns>
    public static string PreviewLabel(string? otherSource) => otherSource is null ? PreviewBadge : PreviewBadge + " · " + SourceLabel(otherSource);

    /// <summary>
    /// Gets the phrase TalkBack says once when every source answered.
    /// </summary>
    /// <param name="count">
    /// The number of cards.
    /// </param>
    /// <returns>
    /// «Поиск завершён: найдено 12».
    /// </returns>
    public static string SearchDone(int count) => "Поиск завершён: найдено " + count.ToString(System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>
    /// Gets the line of one source of an album: «Soulseek · FLAC · 12/12».
    /// </summary>
    /// <param name="source">
    /// The result of the source.
    /// </param>
    /// <param name="total">
    /// The number of tracks of the edition, when known.
    /// </param>
    /// <returns>
    /// The text.
    /// </returns>
    public static string AlbumSourceLine(RawResult source, int? total) => string.Join(" · ", new[]
    {
        SourceLabel(source.Source), QualityCaption(source.Format),
        source.TrackCount is { } have && total is > 0 ? have.ToString(System.Globalization.CultureInfo.InvariantCulture) + "/" + total.Value.ToString(System.Globalization.CultureInfo.InvariantCulture) : "",
    }.Where(p => p.Length > 0));

    /// <summary>
    /// Gets what a source that failed says when the owner presses it: what happened and what to do.
    /// </summary>
    /// <param name="state">
    /// The state of the source.
    /// </param>
    /// <returns>
    /// «Bandcamp не ответил. Попробуйте позже или выберите другой источник».
    /// </returns>
    public static string SourceReason(SourceState state) => state.Failure switch
    {
        SourceFailure.SignInRequired => $"Сессия {state.Name} завершена. Войдите снова, чтобы искать в нём",
        SourceFailure.NeedsChannels => "Telegram ищет только в выбранных каналах. Выберите их в «Мои каналы»",
        SourceFailure.Paused => (state.Wait is { } wait ? Texts.TelegramTexts.Asked(wait) : "Telegram попросил подождать") +
            ". Другие источники ищут как обычно",
        SourceFailure.ExcludedPhrase => "Сервер Soulseek не ищет по фразе из этого запроса. Измените запрос",
        SourceFailure.ConnectionLost => $"Соединение с {state.Name} потеряно. Попробуйте позже",
        SourceFailure.Disabled => $"{state.Name} выключен в настройках",
        SourceFailure.Broken => $"{state.Name} ответил непонятно. Попробуйте позже или обновите приложение",
        SourceFailure.SiteChanged => $"{state.Name} изменил сайт. Попробуйте позже или обновите приложение",
        SourceFailure.Blocked => $"{state.Name} недоступен из текущей сети. Попробуйте позже или выберите другой источник",
        _ => $"{state.Name} не ответил. Попробуйте позже или выберите другой источник",
    };

    /// <summary>
    /// «ничего не найдено».
    /// </summary>
    public const string StatusNothing = "ничего не найдено";

    /// <summary>
    /// «нужен вход».
    /// </summary>
    public const string StatusSignIn = "нужен вход";

    /// <summary>
    /// «Войти».
    /// </summary>
    public const string SignIn = "Войти";

    /// <summary>
    /// «официальнее».
    /// </summary>
    public const string MoreOfficial = "официальнее";

    /// <summary>
    /// «качество выше».
    /// </summary>
    public const string HigherQuality = "качество выше";

    /// <summary>
    /// «свободный слот».
    /// </summary>
    public const string FreeSlot = "свободный слот";

    /// <summary>
    /// «длительность отличается».
    /// </summary>
    public const string DurationDiffers = "длительность отличается";

    /// <summary>
    /// The chip of the source.
    /// </summary>
    public const string FilterSource = "Источник";

    /// <summary>
    /// The chip of the format.
    /// </summary>
    public const string FilterFormat = "Формат";

    /// <summary>
    /// The chip of full albums.
    /// </summary>
    public const string FilterFullAlbum = "Только полный альбом";

    /// <summary>
    /// The chip that clears the filters.
    /// </summary>
    public const string FilterReset = "Сбросить";

    /// <summary>
    /// The option that clears the filter of the source.
    /// </summary>
    public const string AnySource = "Все источники";

    /// <summary>
    /// The option that clears the filter of the format.
    /// </summary>
    public const string AnyFormat = "Любой формат";

    /// <summary>
    /// The state when the filters hide every card.
    /// </summary>
    public const string FilteredOut = "Под фильтры ничего не подходит";

    /// <summary>
    /// The hint of the state when the filters hide every card.
    /// </summary>
    public const string FilteredOutText = "Сбросьте фильтры или выберите другие";

    /// <summary>
    /// The title of the sheet of the sources of an album.
    /// </summary>
    public const string AlbumSourcesTitle = "Источники альбома";

    /// <summary>
    /// The name of the line of the sources for TalkBack.
    /// </summary>
    public const string SourcesStatusName = "Состояние источников";


    /// <summary>
    /// Gets the title of the mini-player in preview.
    /// </summary>
    /// <param name="info">
    /// The preview.
    /// </param>
    /// <returns>
    /// The title and the artist.
    /// </returns>
    public static string PreviewLine(PreviewInfo info) => string.IsNullOrEmpty(info.Artist) ? info.Title : $"{info.Title} · {info.Artist}";
}
