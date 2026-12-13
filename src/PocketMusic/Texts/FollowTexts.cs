using System.Globalization;
using PocketMusic.Core.Acquisition;
using PocketMusic.Core.Acquisition.Discography;
using PocketMusic.Core.Acquisition.Follow;
using PocketMusic.Core.Text;
using PocketMusic.Resources;

namespace PocketMusic.Texts;

/// <summary>
/// The texts of the subscriptions to artists: the button and the menu item, the snackbars, the settings sheet, «Подписки», the offer
/// after a discography, the switches of «Внешние сервисы» and the notification of new releases.
/// </summary>
public static class FollowTexts
{
    internal static string Follow => Strings.Follow_Follow;
    internal static string Following => Strings.Follow_Following;
    internal static string Unfollow => Strings.Follow_Unfollow;
    internal static string Configure => Strings.Follow_Configure;
    internal static string Unfollowed => Strings.Follow_Unfollowed;
    internal static string Undo => Strings.Follow_Undo;
    internal static string SettingsTitle => Strings.Follow_SettingsTitle;
    internal static string ModeHeading => Strings.Follow_ModeHeading;
    internal static string RadarOnly => Strings.Follow_RadarOnly;
    internal static string AutoDownload => Strings.Follow_AutoDownload;
    internal static string AutoShort => Strings.Follow_AutoShort;
    internal static string TypesHeading => Strings.Follow_TypesHeading;
    internal static string TypesHint => Strings.Follow_TypesHint;
    internal static string Done => Strings.Follow_Done;
    internal static string Title => Strings.Follow_Title;
    internal static string EmptyTitle => Strings.Follow_EmptyTitle;
    internal static string EmptyText => Strings.Follow_EmptyText;
    internal static string EmptyAction => Strings.Follow_EmptyAction;
    internal static string CheckOff => Strings.Follow_CheckOff;
    internal static string TurnOn => Strings.Follow_TurnOn;
    internal static string NewReleases => Strings.Follow_NewReleases;
    internal static string NewMark => Strings.Follow_NewMark;
    internal static string OfferTitle => Strings.Follow_OfferTitle;
    internal static string OfferText => Strings.Follow_OfferText;
    internal static string OfferToggle => Strings.Follow_OfferToggle;
    internal static string Later => Strings.Follow_Later;
    internal static string PrivacyNewReleases => Strings.Follow_PrivacyNewReleases;
    internal static string PrivacyNewReleasesHint => Strings.Follow_PrivacyNewReleasesHint;
    internal static string PrivacySubscriptionDownloads => Strings.Follow_PrivacySubscriptionDownloads;
    internal static string PrivacySubscriptionDownloadsHint => Strings.Follow_PrivacySubscriptionDownloadsHint;
    internal static string WishlistOrigin => Strings.Follow_WishlistOrigin;
    internal static string DownloadLabel => Strings.Follow_DownloadLabel;

    /// <summary>
    /// The name of the notification channel of new releases.
    /// </summary>
    public static string Channel => Strings.Follow_Channel;

    /// <summary>
    /// The description of the notification channel of new releases.
    /// </summary>
    public static string ChannelDescription => Strings.Follow_ChannelDescription;

    /// <summary>
    /// The snackbar of a new subscription: «Вы подписаны на Radiohead».
    /// </summary>
    /// <param name="artist">
    /// The name of the artist.
    /// </param>
    /// <returns>
    /// The text.
    /// </returns>
    internal static string Followed(string artist) => Loc.Format(Strings.Follow_Followed, artist);

    /// <summary>
    /// The entry of «Библиотека > Исполнители»: «Подписки (12)».
    /// </summary>
    /// <param name="count">
    /// The number of subscriptions.
    /// </param>
    /// <returns>
    /// The text.
    /// </returns>
    internal static string Subscriptions(int count) => $"{Title} ({TextFormat.Number(count)})";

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
        ReleaseTypes.Album => Strings.Follow_TypeAlbums,
        ReleaseTypes.Ep => "EP",
        ReleaseTypes.Single => Strings.Follow_TypeSingles,
        ReleaseTypes.Live => Strings.Follow_TypeLive,
        ReleaseTypes.Compilation => Strings.Follow_TypeCompilations,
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
        return chosen.Count == 0 ? Strings.Follow_NoTypes : string.Join(", ", chosen);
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
        ? Loc.Format(Strings.Follow_SinceTitle, title)
        : Loc.Format(Strings.Follow_SinceDate, Day(artist.SinceDate));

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
        FollowCheckState.Failed when artist.LastCheckAt is { } at => Loc.Format(Strings.Follow_CheckFailed, When(at, now)),
        FollowCheckState.NeedsChoice => Strings.Follow_NeedsChoice,
        _ when artist.LastOkAt is { } ok => Loc.Format(Strings.Follow_CheckedAt, When(ok, now)),
        _ => Strings.Follow_NotChecked,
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
        return found.Count == 1 ? text : Loc.Format(Strings.Follow_AndMore, text, TextFormat.Number(found.Count - 1));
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
        "owned" => Strings.Downloads_AlreadyCollected,
        "wishlist" => Strings.Follow_InWishlist,
        "queued" => job switch
        {
            null => "",
            { State: DownloadState.Imported } => Strings.Follow_Downloaded,
            { State: DownloadState.Cancelled } => Strings.Follow_DownloadCancelled,
            { State: DownloadState.Failed } => Strings.Follow_NotDownloaded,
            { State: DownloadState.Paused } => Strings.Downloads_Paused,
            { State: DownloadState.WaitingForNetwork } => Strings.Downloads_ReasonWifiRequired,
            { State: DownloadState.WaitingForUser, Reason: DownloadReason.LowSpace } => Strings.Downloads_ReasonLowSpace,
            { State: DownloadState.WaitingForUser } => Strings.Downloads_StageWaitingForUser,
            _ => Strings.Downloads_Downloading,
        },
        _ => "",
    };

    private static string TypeName(ReleaseTypes types) =>
        types.HasFlag(ReleaseTypes.Live) ? Strings.Follow_KindLive : types.HasFlag(ReleaseTypes.Compilation) ? Strings.Follow_KindCompilation
        : types.HasFlag(ReleaseTypes.Album) ? Strings.Follow_KindAlbum : types.HasFlag(ReleaseTypes.Ep) ? "EP"
        : types.HasFlag(ReleaseTypes.Single) ? Strings.Follow_KindSingle : "";

    private static string Day(string? date) => FollowDates.Earliest(date) is { } day
        ? TextFormat.Current.Date(day.ToDateTime(TimeOnly.MinValue), withYear: true)
        : Strings.Follow_SinceToday;

    private static string When(DateTimeOffset time, DateTimeOffset now)
    {
        var local = time.ToLocalTime();
        var today = now.ToLocalTime().Date;
        var clock = local.ToString("HH:mm", CultureInfo.InvariantCulture);
        if (local.Date == today)
            return Loc.Format(Strings.Follow_Today, clock);
        if (local.Date == today.AddDays(-1))
            return Loc.Format(Strings.Follow_Yesterday, clock);
        return TextFormat.Current.Date(local.Date, withYear: local.Year != today.Year) + ", " + clock;
    }
}
