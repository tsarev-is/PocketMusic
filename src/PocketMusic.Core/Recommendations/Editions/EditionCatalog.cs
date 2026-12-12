using PocketMusic.Core.Resources;
namespace PocketMusic.Core.Recommendations.Editions;

/// <summary>
/// A list the app makes by a schedule.
/// </summary>
/// <param name="Generator">
/// A code of <see cref="RecommendationSurfaces"/>.
/// </param>
/// <param name="TitleKey">
/// The resource key of its name in <see cref="CoreStrings" />; a mix adds its number.
/// </param>
/// <param name="Day">
/// The day of the week a new edition comes out, or <see langword="null"/> for every day.
/// </param>
/// <param name="Hour">
/// The hour it comes out, by the clock of the phone.
/// </param>
/// <param name="Size">
/// How many tracks an edition has at most.
/// </param>
public sealed record EditionList(string Generator, string TitleKey, DayOfWeek? Day, int Hour, int Size)
{
    /// <summary>
    /// Its name in the interface language.
    /// </summary>
    public string Title => CoreStrings.ResourceManager.GetString(TitleKey, System.Globalization.CultureInfo.CurrentUICulture) ?? TitleKey;

    /// <summary>
    /// The hours between two editions of a list that comes out several times a day, counted from <see cref="Hour"/>; <see langword="null"/> for
    /// the others.
    /// </summary>
    public int? Every { get; init; }

    /// <summary>
    /// The name of one list of the generator.
    /// </summary>
    /// <param name="slot">
    /// The number of a mix, 0 for the other lists.
    /// </param>
    /// <returns>
    /// «Микс 2», «Радар релизов».
    /// </returns>
    public string TitleOf(int slot) => slot > 0 ? FormattableString.Invariant($"{Title} {slot}") : Title;
}

/// <summary>
/// The generated lists with their schedule.
/// </summary>
public static class EditionCatalog
{
    /// <summary>
    /// The greatest number of mixes.
    /// </summary>
    public const int MaxMixes = 6;

    /// <summary>
    /// The stable queue identity of a frozen edition, including one whose playlist has expired.
    /// </summary>
    /// <param name="edition">
    /// The edition being played.
    /// </param>
    /// <returns>
    /// A queue source tied to the issue ID.
    /// </returns>
    public static Playback.QueueSource Source(Edition edition) =>
        new(edition.List.Generator, FormattableString.Invariant($"issue:{edition.Id}"), edition.Title);

    /// <summary>
    /// Reads an edition ID. Numeric source IDs from earlier queues refer to a temporary playlist.
    /// </summary>
    /// <param name="source">
    /// The current queue source.
    /// </param>
    /// <returns>
    /// The issue ID, or <see langword="null"/> for a different source.
    /// </returns>
    public static long? IssueOf(Playback.QueueSource? source) =>
        source is not null && Find(source.Type) is not null ? ParseIssueId(source.Id) : null;

    internal static long? ParseIssueId(string? id) =>
        id is not null && id.StartsWith("issue:", StringComparison.Ordinal) &&
        long.TryParse(id.AsSpan(6), System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var issue) ? issue : null;

    /// <summary>
    /// «Микс N».
    /// </summary>
    public static readonly EditionList Mix = new(RecommendationSurfaces.Mix, "Editions.Mix", null, 4, 50);

    /// <summary>
    /// «На повторе».
    /// </summary>
    public static readonly EditionList OnRepeat = new(RecommendationSurfaces.OnRepeat, "Editions.OnRepeat", null, 4, 30);

    /// <summary>
    /// «Любимое, микс».
    /// </summary>
    public static readonly EditionList FavoritesMix = new(RecommendationSurfaces.FavoritesMix, "Editions.FavoritesMix", DayOfWeek.Wednesday, 4, 40);

    /// <summary>
    /// «Радар релизов».
    /// </summary>
    public static readonly EditionList ReleaseRadar = new(RecommendationSurfaces.ReleaseRadar, "Editions.ReleaseRadar", DayOfWeek.Friday, 6, 30);

    /// <summary>
    /// «Открытия недели».
    /// </summary>
    public static readonly EditionList Discoveries = new(RecommendationSurfaces.WeeklyDiscoveries, "Editions.Discoveries", DayOfWeek.Monday, 4, 30);

    /// <summary>
    /// «Забытое любимое».
    /// </summary>
    public static readonly EditionList ForgottenFavorites = new(RecommendationSurfaces.ForgottenFavorites, "Editions.ForgottenFavorites", DayOfWeek.Sunday, 4, 30);

    /// <summary>
    /// «Настроение недели».
    /// </summary>
    public static readonly EditionList WeeklyMood = new(RecommendationSurfaces.WeeklyMood, "Editions.WeeklyMood", DayOfWeek.Monday, 4, 25);

    /// <summary>
    /// «Сейчас подходит».
    /// </summary>
    public static readonly EditionList RightNow = new(RecommendationSurfaces.RightNow, "Editions.RightNow", null, 0, 30) { Every = 4 };

    /// <summary>
    /// Every list in the order it is shown.
    /// </summary>
    public static IReadOnlyList<EditionList> All { get; } = [Mix, OnRepeat, FavoritesMix, WeeklyMood, RightNow, ReleaseRadar, Discoveries, ForgottenFavorites];

    /// <summary>
    /// Finds a list by its code.
    /// </summary>
    /// <param name="generator">
    /// The code.
    /// </param>
    /// <returns>
    /// The list, or <see langword="null"/> for another code.
    /// </returns>
    public static EditionList? Find(string generator) => All.FirstOrDefault(l => l.Generator == generator);
}
