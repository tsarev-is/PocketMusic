using System.Globalization;

namespace PocketMusic.Core.Recommendations.Recaps;

/// <summary>
/// The names and the codes of the recaps.
/// </summary>
public static class RecapNames
{
    /// <summary>
    /// What the codes of <c>playlist.source</c> begin with. A recap sums up what the owner chose: it is no recommendation.
    /// </summary>
    internal const string SourcePrefix = "recap.";

    private static readonly string[] Months =
        ["января", "февраля", "марта", "апреля", "мая", "июня", "июля", "августа", "сентября", "октября", "ноября", "декабря"];

    /// <summary>
    /// The name of a recap and of its playlist.
    /// </summary>
    /// <param name="period">
    /// The period.
    /// </param>
    /// <returns>
    /// «Итоги февраля», «Мой 2026».
    /// </returns>
    public static string Title(RecapPeriod period) => period.Kind == RecapKind.Month
        ? "Итоги " + Months[period.Start.Month - 1]
        : "Мой " + period.Start.Year.ToString(CultureInfo.InvariantCulture);

    /// <summary>
    /// The generator of the playlists of a kind (<c>playlist.source</c>).
    /// </summary>
    /// <param name="kind">
    /// The kind.
    /// </param>
    /// <returns>
    /// <c>recap.month</c> or <c>recap.year</c>.
    /// </returns>
    public static string Generator(RecapKind kind) => SourcePrefix + Code(kind);

    internal static string Code(RecapKind kind) => kind == RecapKind.Month ? "month" : "year";
}

/// <summary>
/// A recap in a list: on «Главная» or in «Статистика».
/// </summary>
/// <param name="Id">
/// <c>recap.id</c>.
/// </param>
/// <param name="Period">
/// The days it counts.
/// </param>
/// <param name="PlayedMs">
/// The time of everything that sounded.
/// </param>
/// <param name="Plays">
/// Counted listens.
/// </param>
/// <param name="Few">
/// There were too few listens for tops.
/// </param>
/// <param name="Delayed">
/// A newer one should be out already: «обновление задержалось».
/// </param>
public sealed record RecapSummary(long Id, RecapPeriod Period, long PlayedMs, long Plays, bool Few, bool Delayed = false)
{
    /// <summary>
    /// «Итоги февраля», «Мой 2026».
    /// </summary>
    public string Title => RecapNames.Title(Period);
}

/// <summary>
/// An artist, an album or a track of a recap with its name of today.
/// </summary>
/// <param name="Id">
/// Its number in the library.
/// </param>
/// <param name="Name">
/// Its name.
/// </param>
/// <param name="Artist">
/// The artists of an album or a track.
/// </param>
/// <param name="Plays">
/// Counted listens.
/// </param>
/// <param name="PlayedMs">
/// The time it sounded.
/// </param>
public sealed record RecapItem(long Id, string Name, string? Artist, long Plays, long PlayedMs)
{
    /// <summary>
    /// A track has a file now.
    /// </summary>
    public bool Playable { get; init; } = true;
}

/// <summary>
/// A recap as it opens: the saved numbers with the names of what is still in the collection and not hidden.
/// </summary>
/// <param name="Id">
/// <c>recap.id</c>.
/// </param>
/// <param name="Period">
/// The days it counts.
/// </param>
/// <param name="Data">
/// The saved numbers.
/// </param>
public sealed record Recap(long Id, RecapPeriod Period, RecapData Data)
{
    /// <summary>
    /// «Итоги февраля», «Мой 2026».
    /// </summary>
    public string Title => RecapNames.Title(Period);

    /// <summary>
    /// The top artists.
    /// </summary>
    public IReadOnlyList<RecapItem> Artists { get; init; } = [];

    /// <summary>
    /// The top albums.
    /// </summary>
    public IReadOnlyList<RecapItem> Albums { get; init; } = [];

    /// <summary>
    /// The tracks of the playlist in their order.
    /// </summary>
    public IReadOnlyList<RecapItem> Tracks { get; init; } = [];

    /// <summary>
    /// «Впервые услышал»: without counts.
    /// </summary>
    public IReadOnlyList<RecapItem> NewArtists { get; init; } = [];

    /// <summary>
    /// The playlist with the top tracks; none when there were too few listens.
    /// </summary>
    public long? PlaylistId { get; init; }

    /// <summary>
    /// The hash of a cover of the main artist, for the color of the cards.
    /// </summary>
    public string? Cover { get; init; }
}
