using System.Globalization;
using PocketMusic.Core.Acquisition;
using PocketMusic.Core.Acquisition.Discography;
using PocketMusic.Core.Acquisition.Follow;
using PocketMusic.Core.Text;

namespace PocketMusic.Texts;

/// <summary>
/// The texts of the subscriptions to artists: the button and the menu item, the snackbars, the settings sheet, «Подписки», the offer
/// after a discography, the switches of «Приватность» and the notification of new releases.
/// </summary>
public static class FollowTexts
{
    private static readonly CultureInfo Russian = CultureInfo.GetCultureInfo("ru-RU");

    internal const string Follow = "Подписаться",
        Following = "Вы подписаны",
        Unfollow = "Отписаться",
        Configure = "Настроить",
        Unfollowed = "Подписка снята",
        Undo = "Отменить",
        SettingsTitle = "Подписка",
        ModeHeading = "Новые релизы",
        RadarOnly = "Только в радаре",
        AutoDownload = "Скачивать автоматически по Wi-Fi",
        AutoShort = "Автозагрузка",
        TypesHeading = "Типы релизов",
        TypesHint = "Какие релизы скачивать автоматически",
        Done = "Готово",
        Title = "Подписки",
        EmptyTitle = "Пока пусто",
        EmptyText = "Подпишитесь на исполнителя на его странице, чтобы видеть новинки",
        EmptyAction = "Исполнители",
        CheckOff = "Проверка новинок выключена в настройках приватности",
        TurnOn = "Включить",
        NewReleases = "Новые релизы",
        NewMark = "новое",
        OfferTitle = "Подписаться на исполнителя?",
        OfferText = "Новые релизы будут видны в радаре",
        OfferToggle = "Скачивать новые релизы автоматически по Wi-Fi",
        Later = "Не сейчас",
        PrivacyNewReleases = "Похожесть и новые релизы",
        PrivacyNewReleasesHint = "Раз в сутки по Wi-Fi приложение спрашивает ListenBrainz и MusicBrainz о похожих исполнителях, а MusicBrainz и о новых релизах " +
            "исполнителей, на которых вы подписаны. Отправляются только идентификаторы исполнителей, без истории и оценок",
        PrivacySubscriptionDownloads = "Загрузки по подпискам",
        PrivacySubscriptionDownloadsHint = "Новые релизы подписок с автозагрузкой скачиваются сами, только по Wi-Fi",
        WishlistOrigin = "из подписки",
        DownloadLabel = "Подписка";

    /// <summary>
    /// The name of the notification channel of new releases.
    /// </summary>
    public const string Channel = "Новые релизы";

    /// <summary>
    /// The description of the notification channel of new releases.
    /// </summary>
    public const string ChannelDescription = "Новые релизы исполнителей, на которых вы подписаны";

    /// <summary>
    /// The snackbar of a new subscription: «Вы подписаны на Radiohead».
    /// </summary>
    /// <param name="artist">
    /// The name of the artist.
    /// </param>
    /// <returns>
    /// The text.
    /// </returns>
    internal static string Followed(string artist) => $"Вы подписаны на {artist}";

    /// <summary>
    /// The entry of «Библиотека → Исполнители»: «Подписки (12)».
    /// </summary>
    /// <param name="count">
    /// The number of subscriptions.
    /// </param>
    /// <returns>
    /// The text.
    /// </returns>
    internal static string Subscriptions(int count) => $"{Title} ({RuNumber.Format(count)})";

    /// <summary>
    /// The mode as the list of subscriptions names it.
    /// </summary>
    /// <param name="mode">
    /// The mode.
    /// </param>
    /// <returns>
    /// «Только в радаре» or «Автозагрузка».
    /// </returns>
    internal static string Mode(FollowMode mode) => mode == FollowMode.AutoDownload ? AutoShort : RadarOnly;

    /// <summary>
    /// Names a release type of the settings sheet.
    /// </summary>
    /// <param name="type">
    /// The type.
    /// </param>
    /// <returns>
    /// «Альбомы», «EP», «Синглы», «Концертные» or «Сборники».
    /// </returns>
    internal static string Type(ReleaseTypes type) => type switch
    {
        ReleaseTypes.Album => "Альбомы",
        ReleaseTypes.Ep => "EP",
        ReleaseTypes.Single => "Синглы",
        ReleaseTypes.Live => "Концертные",
        ReleaseTypes.Compilation => "Сборники",
        _ => type.ToString(),
    };

    /// <summary>
    /// The chosen release types: «Альбомы, EP».
    /// </summary>
    /// <param name="types">
    /// The types.
    /// </param>
    /// <returns>
    /// The text; «Типы не выбраны» when none is.
    /// </returns>
    internal static string Types(ReleaseTypes types)
    {
        var chosen = FollowedArtist.Choosable.Where(t => types.HasFlag(t)).Select(Type).ToList();
        return chosen.Count == 0 ? "Типы не выбраны" : string.Join(", ", chosen);
    }

    /// <summary>
    /// The line of the automatic downloads: «Будут скачиваться релизы, вышедшие после «OK Computer»».
    /// </summary>
    /// <param name="artist">
    /// The subscription.
    /// </param>
    /// <returns>
    /// The text.
    /// </returns>
    internal static string Since(FollowedArtist artist) => artist.SinceTitle is { } title
        ? $"Будут скачиваться релизы, вышедшие после «{title}»"
        : $"Будут скачиваться релизы, вышедшие после {Day(artist.SinceDate)}";

    /// <summary>
    /// The state of the checks of an artist in «Подписки».
    /// </summary>
    /// <param name="artist">
    /// The subscription.
    /// </param>
    /// <param name="now">
    /// The time now.
    /// </param>
    /// <returns>
    /// «Проверено сегодня, 03:10», «Последняя проверка не удалась · 12 декабря, 03:10» and so on.
    /// </returns>
    internal static string Check(FollowedArtist artist, DateTimeOffset now) => artist.CheckState switch
    {
        FollowCheckState.Failed when artist.LastCheckAt is { } at => $"Последняя проверка не удалась · {When(at, now)}",
        FollowCheckState.NeedsChoice => "Не найден в MusicBrainz. Выберите исполнителя на его странице",
        _ when artist.LastOkAt is { } ok => $"Проверено {When(ok, now)}",
        _ => "Ещё не проверялось",
    };

    /// <summary>
    /// The second line of a subscription: the mode and the types.
    /// </summary>
    /// <param name="artist">
    /// The subscription.
    /// </param>
    /// <returns>
    /// «Только в радаре · Альбомы, EP» or «Автозагрузка · Альбомы, EP».
    /// </returns>
    internal static string Summary(FollowedArtist artist) => $"{Mode(artist.Mode)} · {Types(artist.Types)}";

    /// <summary>
    /// The text of the notification of a check: «Radiohead · OK Computer и ещё 2».
    /// </summary>
    /// <param name="found">
    /// The new releases of the check.
    /// </param>
    /// <returns>
    /// The text, or <see langword="null"/> when nothing was found.
    /// </returns>
    public static string? Notification(IReadOnlyList<FollowedRelease> found)
    {
        if (found.Count == 0)
            return null;
        var first = found[0];
        var text = $"{first.Artist} · {first.Title}";
        return found.Count == 1 ? text : $"{text} и ещё {RuNumber.Format(found.Count - 1)}";
    }

    /// <summary>
    /// The title of the notification of a check.
    /// </summary>
    public static string NotificationTitle => Channel;

    /// <summary>
    /// The second line of a new release in «Подписки»: «Radiohead · Альбом · 2026-12-08 · Скачивается».
    /// </summary>
    /// <param name="release">
    /// The release.
    /// </param>
    /// <param name="status">
    /// What its automatic download does now (<see cref="Status"/>).
    /// </param>
    /// <returns>
    /// The text.
    /// </returns>
    internal static string Release(FollowedRelease release, string status = "") => string.Join(" · ", new[]
    {
        release.Artist,
        TypeName(release.Types),
        release.Date ?? "",
        status,
    }.Where(s => s.Length > 0));

    /// <summary>
    /// What the automatic download of a new release does now, read from its download: «Скачивается», «Скачано», «Ждёт Wi-Fi» and so on.
    /// </summary>
    /// <param name="release">
    /// The release.
    /// </param>
    /// <param name="job">
    /// The album job the subscription queued, or <see langword="null"/> when there is none (also after it was removed, or after a
    /// restore of a copy without the downloads).
    /// </param>
    /// <returns>
    /// The status, or an empty string when there is nothing to tell.
    /// </returns>
    internal static string Status(FollowedRelease release, DownloadJob? job) => release.AutoState switch
    {
        "owned" => "Уже в коллекции",
        "wishlist" => "В желаемом",
        "queued" => job switch
        {
            null => "",
            { State: DownloadState.Imported } => "Скачано",
            { State: DownloadState.Cancelled } => "Загрузка отменена",
            { State: DownloadState.Failed } => "Не скачано",
            { State: DownloadState.Paused } => "На паузе",
            { State: DownloadState.WaitingForNetwork } => "Ждёт Wi-Fi",
            { State: DownloadState.WaitingForUser, Reason: DownloadReason.LowSpace } => "Мало места",
            { State: DownloadState.WaitingForUser } => "Ждёт действия",
            _ => "Скачивается",
        },
        _ => "",
    };

    private static string TypeName(ReleaseTypes types) =>
        types.HasFlag(ReleaseTypes.Live) ? "Концертный" : types.HasFlag(ReleaseTypes.Compilation) ? "Сборник"
        : types.HasFlag(ReleaseTypes.Album) ? "Альбом" : types.HasFlag(ReleaseTypes.Ep) ? "EP" : types.HasFlag(ReleaseTypes.Single) ? "Сингл" : "";

    private static string Day(string? date) => FollowDates.Earliest(date) is { } day
        ? day.ToDateTime(TimeOnly.MinValue).ToString("d MMMM yyyy", Russian)
        : "сегодняшнего дня";

    private static string When(DateTimeOffset time, DateTimeOffset now)
    {
        var local = time.ToLocalTime();
        var today = now.ToLocalTime().Date;
        var clock = local.ToString("HH:mm", CultureInfo.InvariantCulture);
        if (local.Date == today)
            return "сегодня, " + clock;
        if (local.Date == today.AddDays(-1))
            return "вчера, " + clock;
        return (local.Year == today.Year ? local.ToString("d MMMM", Russian) : local.ToString("d MMMM yyyy", Russian)) + ", " + clock;
    }
}
