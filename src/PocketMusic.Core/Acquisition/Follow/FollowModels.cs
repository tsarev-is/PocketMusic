using System.Globalization;
using PocketMusic.Core.Acquisition.Discography;

namespace PocketMusic.Core.Acquisition.Follow;

/// <summary>
/// What a subscription does with the new releases of the artist.
/// </summary>
public enum FollowMode
{
    /// <summary>
    /// «Только в радаре»: the new releases are shown, nothing is downloaded.
    /// </summary>
    RadarOnly,

    /// <summary>
    /// «Скачивать автоматически по Wi-Fi»: the new releases of the chosen types are downloaded too.
    /// </summary>
    AutoDownload,
}

/// <summary>
/// How the last check of new releases of an artist went.
/// </summary>
public enum FollowCheckState
{
    /// <summary>
    /// Not checked yet.
    /// </summary>
    NotChecked,

    /// <summary>
    /// The last check went through.
    /// </summary>
    Checked,

    /// <summary>
    /// The last check failed (MusicBrainz did not answer); the next one repeats it.
    /// </summary>
    Failed,

    /// <summary>
    /// MusicBrainz has no single artist of the name and none was chosen: the artist is not checked until the owner chooses one.
    /// </summary>
    NeedsChoice,
}

/// <summary>
/// The artist to subscribe to: one of the collection, or one of the network with what the owner chose for it.
/// </summary>
/// <param name="Name">
/// The name of the artist.
/// </param>
/// <param name="LocalId">
/// The artist of the collection, if any.
/// </param>
/// <param name="Mbid">
/// The artist of MusicBrainz the owner chose, if any.
/// </param>
/// <param name="Source">
/// The source of the artist page (<c>YouTubeMusic</c>, <c>Bandcamp</c>), if the artist came from one.
/// </param>
/// <param name="SourceId">
/// The ID of the artist on that source.
/// </param>
public sealed record FollowTarget(string Name, long? LocalId = null, string? Mbid = null, string? Source = null, string? SourceId = null);

/// <summary>
/// A subscription to an artist.
/// </summary>
/// <param name="Id">
/// The artist in the library.
/// </param>
/// <param name="Name">
/// The name of the artist.
/// </param>
/// <param name="Mbid">
/// The artist of MusicBrainz the check asks about.
/// </param>
/// <param name="Mode">
/// What is done with new releases.
/// </param>
/// <param name="Types">
/// The release types the automatic downloads take.
/// </param>
/// <param name="SinceDate">
/// The first release date of the last release known when the automatic downloads were switched on; only later releases are downloaded.
/// </param>
/// <param name="SinceTitle">
/// The title of that release, or <see langword="null"/> when no release was known (the date is the day of the switch).
/// </param>
public sealed record FollowedArtist(long Id, string Name, string? Mbid, FollowMode Mode, ReleaseTypes Types, string? SinceDate, string? SinceTitle)
{
    /// <summary>
    /// The release types the owner can choose, in the order of the settings sheet.
    /// </summary>
    public static readonly IReadOnlyList<ReleaseTypes> Choosable =
        [ReleaseTypes.Album, ReleaseTypes.Ep, ReleaseTypes.Single, ReleaseTypes.Live, ReleaseTypes.Compilation];

    /// <summary>
    /// The release types of a new subscription: albums and EP.
    /// </summary>
    public const ReleaseTypes DefaultTypes = ReleaseTypes.Album | ReleaseTypes.Ep;

    /// <summary>
    /// When the subscription was made.
    /// </summary>
    public DateTimeOffset? FollowedAt { get; init; }

    /// <summary>
    /// The source of the artist when it came from an artist page of one.
    /// </summary>
    public string? Source { get; init; }

    /// <summary>
    /// The ID of the artist on <see cref="Source"/>.
    /// </summary>
    public string? SourceId { get; init; }

    /// <summary>
    /// When new releases were last checked, successfully or not.
    /// </summary>
    public DateTimeOffset? LastCheckAt { get; init; }

    /// <summary>
    /// When new releases were last checked successfully.
    /// </summary>
    public DateTimeOffset? LastOkAt { get; init; }

    /// <summary>
    /// How the last check went.
    /// </summary>
    public FollowCheckState CheckState { get; init; }
}

/// <summary>
/// A release of a followed artist the checks know.
/// </summary>
/// <param name="ArtistId">
/// The artist in the library.
/// </param>
/// <param name="Artist">
/// The name of the artist.
/// </param>
/// <param name="Key">
/// The release group of MusicBrainz.
/// </param>
/// <param name="Title">
/// The title of the release.
/// </param>
/// <param name="Types">
/// The release types.
/// </param>
/// <param name="Date">
/// The first release date, in the precision MusicBrainz knows it.
/// </param>
/// <param name="FoundAt">
/// When a check first found it.
/// </param>
/// <param name="IsNew">
/// Whether it is a new release: found after the first check, with a first release date of at most 14 days ago.
/// </param>
public sealed record FollowedRelease(long ArtistId, string Artist, string Key, string Title, ReleaseTypes Types, string? Date,
    DateTimeOffset FoundAt, bool IsNew)
{
    /// <summary>
    /// What the automatic download did with it: <c>queued</c>, <c>owned</c>, <c>wishlist</c>, <c>skipped</c>, or nothing yet.
    /// </summary>
    public string? AutoState { get; init; }

    /// <summary>
    /// The album job the automatic download queued.
    /// </summary>
    public long? JobId { get; init; }
}

/// <summary>
/// The first release dates of MusicBrainz («2024», «2024-05», «2024-05-17») as the days they can mean.
/// </summary>
public static class FollowDates
{
    /// <summary>
    /// How long a release counts as new.
    /// </summary>
    public static readonly TimeSpan NewWindow = TimeSpan.FromDays(14);

    /// <summary>
    /// Gives the first day a date can mean.
    /// </summary>
    /// <param name="date">
    /// The date of MusicBrainz.
    /// </param>
    /// <returns>
    /// The day, or <see langword="null"/> for a missing or unreadable date.
    /// </returns>
    public static DateOnly? Earliest(string? date) => Parse(date) is { } parsed ? parsed.Start : null;

    /// <summary>
    /// Gives the last day a date can mean.
    /// </summary>
    /// <param name="date">
    /// The date of MusicBrainz.
    /// </param>
    /// <returns>
    /// The day, or <see langword="null"/> for a missing or unreadable date.
    /// </returns>
    public static DateOnly? Latest(string? date) => Parse(date) is { } parsed ? parsed.End : null;

    /// <summary>
    /// Tells whether a release is new: the first day its first release date can mean is within the last 14 days and not later than today.
    /// A release of «2026» or «2026-03» is new only when the whole year or month began within them.
    /// </summary>
    /// <param name="date">
    /// The first release date.
    /// </param>
    /// <param name="today">
    /// Today.
    /// </param>
    /// <returns>
    /// <see langword="true"/> for a new release.
    /// </returns>
    public static bool IsFresh(string? date, DateOnly today) =>
        Earliest(date) is { } start && start >= WindowStart(today) && start <= today;

    /// <summary>
    /// Tells whether a date of a year or a month cannot tell yet whether the release is new: some of its days are within the last 14
    /// days, others are before. The check decides about such a release once the whole date is past the window.
    /// </summary>
    /// <param name="date">
    /// The first release date.
    /// </param>
    /// <param name="today">
    /// Today.
    /// </param>
    /// <returns>
    /// <see langword="true"/> while the date is uncertain.
    /// </returns>
    public static bool IsUncertain(string? date, DateOnly today) =>
        Earliest(date) is { } start && Latest(date) is { } end && start < WindowStart(today) && end >= WindowStart(today);

    private static DateOnly WindowStart(DateOnly today) => today.AddDays(-(int)NewWindow.TotalDays);

    /// <summary>
    /// Tells whether a release surely came out after another date: a release of «2024» is not after «2024-05-17».
    /// </summary>
    /// <param name="date">
    /// The first release date of the release.
    /// </param>
    /// <param name="since">
    /// The date it must be after; none means any dated release is.
    /// </param>
    /// <returns>
    /// <see langword="true"/> when every day the release date can mean is later than every day of <paramref name="since"/>.
    /// </returns>
    public static bool IsAfter(string? date, string? since) =>
        Earliest(date) is { } start && (Latest(since) is not { } end || start > end);

    /// <summary>
    /// Writes a day as a date of MusicBrainz.
    /// </summary>
    /// <param name="day">
    /// The day.
    /// </param>
    /// <returns>
    /// The date («2026-12-12»).
    /// </returns>
    public static string Format(DateOnly day) => day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    private static (DateOnly Start, DateOnly End)? Parse(string? date)
    {
        if (string.IsNullOrWhiteSpace(date))
            return null;
        var parts = date.Trim().Split('-');
        if (!int.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out var year) || year is < 1 or > 9999)
            return null;
        if (parts.Length == 1)
            return (new(year, 1, 1), new(year, 12, 31));
        if (!int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var month) || month is < 1 or > 12)
            return null;
        var days = DateTime.DaysInMonth(year, month);
        if (parts.Length == 2)
            return (new(year, month, 1), new(year, month, days));
        if (!int.TryParse(parts[2], NumberStyles.None, CultureInfo.InvariantCulture, out var day) || day < 1 || day > days)
            return null;
        return (new(year, month, day), new(year, month, day));
    }
}
