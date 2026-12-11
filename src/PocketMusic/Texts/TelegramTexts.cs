using System.Globalization;
using PocketMusic.Core.Library.Import;
using PocketMusic.Core.Sources.Telegram;
using PocketMusic.Core.Text;

namespace PocketMusic.Texts;

/// <summary>
/// The texts of Telegram: the sign-in, «Мои каналы», the feed of a channel, the status in the search and the reasons in «Загрузки».
/// </summary>
internal static class TelegramTexts
{
    internal const string Title = "Telegram";
    internal const string AppDataHint =
        "Telegram пускает сторонние приложения по данным, которые владелец аккаунта регистрирует сам. Откройте my.telegram.org, " +
        "войдите, создайте приложение в разделе «API development tools» и скопируйте api_id и api_hash.";
    internal const string ApiId = "api_id";
    internal const string ApiHash = "api_hash";
    internal const string OpenSite = "Открыть my.telegram.org";
    internal const string SiteAddress = "https://my.telegram.org";
    internal const string Continue = "Продолжить";
    internal const string AppDataRejected = "Telegram не принял данные приложения. Проверьте api_id и api_hash";
    internal const string Phone = "Номер телефона";
    internal const string PhoneHint = "Код придёт в Telegram на другом устройстве или в SMS";
    internal const string SendCode = "Получить код";
    internal const string PhoneInvalid = "Неверный номер телефона. Проверьте номер и код страны";
    internal const string Code = "Код из Telegram";
    internal const string SignIn = "Войти";
    internal const string CodeInvalid = "Неверный код. Проверьте сообщение от Telegram";
    internal const string CodeExpired = "Код устарел";
    internal const string ResendCode = "Отправить код ещё раз";
    internal const string ChangePhone = "Изменить номер";
    internal const string ChangeAppData = "Изменить данные приложения";
    internal const string Password = "Облачный пароль";
    internal const string PasswordNote = "У аккаунта включена двухэтапная проверка. Пароль не сохраняется на телефоне";
    internal const string Unreachable = "Telegram недоступен из текущей сети. Попробуйте позже";
    internal const string SignedOut = "Не выполнен вход";
    internal const string SessionEnded = "Сессия завершена";
    internal const string SignInAgain = "Войти снова";
    internal const string Channels = "Мои каналы";
    internal const string GlobalSearch = "Глобальный поиск Telegram";
    internal const string GlobalSearchHint = "Ищет по всем чатам аккаунта. Telegram отдаёт только часть результатов";
    internal const string BackgroundRefresh = "Обновлять ленту каналов в фоне";
    internal const string BackgroundRefreshHint = "Не чаще раза в 6 ч, при сети и заряженной батарее. Файлы не скачиваются";
    internal const string SignOut = "Выйти";
    internal const string SignOutTitle = "Выйти из Telegram?";
    internal const string SignOutText =
        "Сессия PocketMusic завершится в Telegram. Загрузки из Telegram будут ждать входа, выбранные каналы сохранятся.";
    internal const string Cancel = "Отмена";
    internal const string SignedOutLocally = "Сессия удалена с телефона. Завершите её в Telegram: «Настройки», затем «Устройства»";

    internal const string Selected = "Выбранные";
    internal const string AllChannels = "Все каналы";
    internal const string NoChannelsTitle = "Нет каналов";
    internal const string NoChannelsText = "Подпишитесь на музыкальные каналы в Telegram, и они появятся здесь";
    internal const string ChannelsFailed = "Не удалось загрузить каналы. Проверьте сеть";
    internal const string Retry = "Повторить";
    internal const string ChannelUnavailable = "Канал недоступен";
    internal const string Deselect = "Убрать из выбранных";
    internal const string PrivateChannel = "Закрытый канал";
    internal const string SelectHint = "Отметьте каналы, которые участвуют в ленте и поиске";

    internal const string SearchInChannel = "Поиск в канале";
    internal const string Refresh = "Обновить";
    internal const string Download = "Скачать";
    internal const string Queued = "В загрузках";
    internal const string Owned = "есть";
    internal const string New = "новое";
    internal const string Unsupported = "Формат не поддерживается";
    internal const string TagsUnknown = "теги не распознаны";
    internal const string NoMusic = "В канале пока нет музыки";
    internal const string NoMusicText = "Новые аудио появятся здесь после обновления";
    internal const string NothingFound = "В этом канале ничего не найдено";
    internal const string SearchEverywhere = "Искать во всех источниках";
    internal const string FeedDisabled = "Обновление ленты отключено";
    internal const string FeedSettings = "Настроить";
    internal const string NotSignedIn = "Войдите в Telegram, чтобы обновить ленту";

    internal const string ChooseChannels = "Выберите каналы";
    internal const string SourceUnavailable = "Источник недоступен";
    internal const string PartialResults = "Telegram: показана часть результатов";
    internal const string Partial = "показана часть результатов";

    internal const string Removed = "Удалено из канала";
    internal const string Forbidden = "Telegram не разрешает скачать этот файл";
    internal const string WaitQueue = "Ждёт очереди";

    internal const string FeedOperation = "Telegram: лента";
    internal const string FeedOperationHint = "Новые аудио выбранных каналов. Если выключить, фоновое обновление ленты тоже остановится";

    /// <summary>
    /// A term: «12 мин» under an hour, whole hours above it («2 ч»).
    /// </summary>
    internal static string Term(TimeSpan wait)
    {
        if (wait.TotalMinutes <= 60)
            return Math.Max(1, (int)Math.Ceiling(wait.TotalMinutes)).ToString(CultureInfo.InvariantCulture) + " мин";
        return ((int)Math.Ceiling(wait.TotalHours)).ToString(CultureInfo.InvariantCulture) + " ч";
    }

    /// <summary>
    /// «Telegram просит подождать 12 мин перед следующей попыткой».
    /// </summary>
    internal static string LoginWait(TimeSpan wait) => $"Telegram просит подождать {Term(wait)} перед следующей попыткой";

    /// <summary>
    /// «Telegram попросил подождать 15 мин».
    /// </summary>
    internal static string Asked(TimeSpan wait) => $"Telegram попросил подождать {Term(wait)}";

    /// <summary>
    /// «Пауза · ещё 9 мин».
    /// </summary>
    internal static string Pause(TimeSpan wait) => "Пауза · ещё " + Term(wait);

    /// <summary>
    /// «Вход выполнен · Иван».
    /// </summary>
    internal static string Ready(string? name) => string.IsNullOrWhiteSpace(name) ? "Вход выполнен" : "Вход выполнен · " + name;

    /// <summary>
    /// «Неверный пароль. Подсказка: …».
    /// </summary>
    internal static string PasswordInvalid(string? hint) =>
        string.IsNullOrWhiteSpace(hint) ? "Неверный пароль" : "Неверный пароль. Подсказка: " + hint;

    /// <summary>
    /// «Подсказка: …».
    /// </summary>
    internal static string Hint(string? hint) => string.IsNullOrWhiteSpace(hint) ? "" : "Подсказка: " + hint;

    /// <summary>
    /// «Новые: 3 · Показать».
    /// </summary>
    internal static string NewItems(int count) => $"Новые: {count.ToString(CultureInfo.InvariantCulture)} · Показать";

    /// <summary>
    /// «Обновлено 3 ч назад · нет сети».
    /// </summary>
    internal static string Offline(DateTimeOffset? refreshed, DateTimeOffset now) =>
        refreshed is { } at ? $"Обновлено {Ago(now - at)} · нет сети" : "Лента ещё не обновлялась · нет сети";

    internal static string Ago(TimeSpan span) => span.TotalMinutes < 1 ? "только что"
        : span.TotalHours < 1 ? $"{(int)span.TotalMinutes} мин назад"
        : span.TotalDays < 1 ? $"{(int)span.TotalHours} ч назад"
        : $"{(int)span.TotalDays} {RuPlural.Day.Form((int)span.TotalDays)} назад";

    /// <summary>
    /// The second line of a feed row: «Artist · 3:45 · MP3 ≈320 · 8,4 МБ».
    /// </summary>
    internal static string Details(TelegramTrack track, long size)
    {
        var parts = new List<string>();
        if (track.Artist is { Length: > 0 } artist)
            parts.Add(artist);
        if (track.DurationMs is { } ms)
            parts.Add(TimeSpan.FromMilliseconds(ms).ToString(ms >= 3_600_000 ? @"h\:mm\:ss" : @"m\:ss", CultureInfo.InvariantCulture));
        parts.Add(track.Quality);
        parts.Add(Megabytes(size));
        return string.Join(" · ", parts);
    }

    internal static string Megabytes(long bytes) => (bytes / 1024d / 1024d).ToString(bytes < 10L * 1024 * 1024 ? "0.0" : "0",
        CultureInfo.GetCultureInfo("ru-RU")) + " МБ";

    /// <summary>
    /// «Архив не импортирован: архив повреждён».
    /// </summary>
    internal static string ArchiveRejected(string? reason)
    {
        if (reason == Core.Sources.Telegram.TelegramArchiveResult.Partial)
            return "Архив импортирован не полностью";
        var text = reason is null ? "" : ImportReason(reason);
        return text.Length == 0 ? "Архив не импортирован" : "Архив не импортирован: " + char.ToLower(text[0], CultureInfo.GetCultureInfo("ru-RU")) + text[1..];
    }

    /// <summary>
    /// The term of a wait saved as <c>FLOOD_WAIT_&lt;seconds&gt;</c> or <c>FLOOD_WAIT_&lt;seconds&gt;@&lt;end&gt;</c>; with the current time
    /// and a saved end, what is left of it.
    /// </summary>
    internal static TimeSpan? WaitOf(string? code, DateTimeOffset? now = null)
    {
        if (code?.StartsWith("FLOOD_WAIT_", StringComparison.Ordinal) != true)
            return null;
        var text = code["FLOOD_WAIT_".Length..];
        var at = text.IndexOf('@', StringComparison.Ordinal);
        if (at >= 0 && now is { } current &&
            long.TryParse(text[(at + 1)..], NumberStyles.None, CultureInfo.InvariantCulture, out var end))
        {
            var left = DateTimeOffset.FromUnixTimeSeconds(end) - current;
            return left > TimeSpan.Zero ? left : null;
        }
        return long.TryParse(at >= 0 ? text[..at] : text, NumberStyles.None, CultureInfo.InvariantCulture, out var seconds)
            ? TimeSpan.FromSeconds(seconds) : null;
    }

    internal static string ImportReason(string reason) => reason switch
    {
        ImportReasons.NotAudio => "в архиве нет аудио",
        ImportReasons.UnsafePath => "в архиве есть файлы с недопустимыми путями",
        ImportReasons.Unreadable => "файлы архива не читаются",
        _ => ImportTexts.Reason(reason, null),
    };
}
