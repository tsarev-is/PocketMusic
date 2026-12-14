namespace PocketMusic.Core.Recommendations.Stats;

/// <summary>
/// Calendar days ending today, using each play's original local date.
/// </summary>
public enum ListeningPeriod
{
    /// <summary>
    /// The last seven days.
    /// </summary>
    Week = 7,

    /// <summary>
    /// The last thirty days.
    /// </summary>
    Month = 30,

    /// <summary>
    /// The last 365 days.
    /// </summary>
    Year = 365,

    /// <summary>
    /// The full local journal.
    /// </summary>
    All = 0,
}

/// <summary>
/// Number of weekly reports to combine before calculating recommendation rates.
/// </summary>
public enum RecommendationPeriod
{
    /// <summary>
    /// One week.
    /// </summary>
    Week = 1,

    /// <summary>
    /// Four consecutive weeks.
    /// </summary>
    FourWeeks = 4,
}

/// <summary>
/// A ranked artist, album or track with its library ID, display name and counted plays.
/// </summary>
/// <param name="Artist">
/// The artist of an album or a track; empty for an artist.
/// </param>
/// <param name="Artwork">
/// The cover in the library, or <see langword="null"/> when there is none.
/// </param>
/// <param name="Release">
/// The album of a track, or <see langword="null"/> when it has none.
/// </param>
public sealed record TopEntry(long Id, string Name, long Plays, string Artist = "", long? Artwork = null, long? Release = null);

/// <summary>
/// Time heard, counted plays, distinct artists and the three top tens for a listening period.
/// </summary>
/// <param name="HasHistory">
/// Whether any local audio was heard, including outside the selected period.
/// </param>
public sealed record ListeningReport(
    long PlayedMs, long Plays, long Artists, bool HasHistory,
    IReadOnlyList<TopEntry> TopArtists, IReadOnlyList<TopEntry> TopAlbums, IReadOnlyList<TopEntry> TopTracks);

/// <summary>
/// Recommendation sources in their display order on the statistics page.
/// </summary>
public enum RecommendationSurface
{
    /// <summary>
    /// The owner's personal radio.
    /// </summary>
    MyRadio,

    /// <summary>
    /// Radio based on a selected item.
    /// </summary>
    SeedRadio,

    /// <summary>
    /// Daily mixes taken together.
    /// </summary>
    Mixes,

    /// <summary>
    /// Frequently repeated tracks.
    /// </summary>
    OnRepeat,

    /// <summary>
    /// A mix drawn from favorites.
    /// </summary>
    FavoritesMix,

    /// <summary>
    /// Favorites the owner has not played recently.
    /// </summary>
    ForgottenFavorites,

    /// <summary>
    /// The prevailing mood of the week.
    /// </summary>
    WeeklyMood,

    /// <summary>
    /// What usually plays at this time of the day.
    /// </summary>
    RightNow,

    /// <summary>
    /// Weekly discoveries.
    /// </summary>
    DiscoverWeekly,

    /// <summary>
    /// New releases from followed artists.
    /// </summary>
    ReleaseRadar,

    /// <summary>
    /// Automatic continuation of the queue.
    /// </summary>
    Autoplay,

    /// <summary>
    /// Recommendations inserted during smart shuffle.
    /// </summary>
    SmartShuffle,
}

/// <summary>
/// Eligible weekly counters summed for one surface over the selected period.
/// </summary>
public sealed record SurfaceMetrics(
    RecommendationSurface Surface, long Impressions = 0, long Played = 0, long EarlySkips = 0, long Completions = 0,
    long Saves = 0, long Rejections = 0, long NewArtists = 0)
{
    /// <summary>
    /// Whether a nonempty row needs the small-sample warning.
    /// </summary>
    public bool LowSample => Impressions is > 0 and < 200;

    /// <summary>
    /// Percentage of plays skipped early.
    /// </summary>
    public decimal EarlySkipPercent => Played == 0 ? 0 : 100m * EarlySkips / Played;

    /// <summary>
    /// Percentage of plays heard to completion.
    /// </summary>
    public decimal CompletionPercent => Played == 0 ? 0 : 100m * Completions / Played;

    /// <summary>
    /// Converts the number of saves or rejections to a rate per hundred impressions.
    /// </summary>
    public decimal PerHundred(long count) => Impressions == 0 ? 0 : 100m * count / Impressions;
}

/// <summary>
/// Latest weekly hit rates as fractions of the same set of completed plays.
/// </summary>
public sealed record WeeklyComparison(DateTimeOffset CalculatedAt, decimal RankingRate, decimal BaselineRate);

/// <summary>
/// Counts in ascending percentile quintiles, followed by the unknown bucket.
/// </summary>
public sealed record Popularity(IReadOnlyList<long> Shown, IReadOnlyList<long> Saved);

/// <summary>
/// The ten surfaces, latest comparison and popularity of external recommendations when available.
/// </summary>
public sealed record RecommendationReport(
    IReadOnlyList<SurfaceMetrics> Surfaces, WeeklyComparison? Comparison, Popularity? Popularity);

/// <summary>
/// Reads local journal summaries and recommendation diagnostics without network access.
/// </summary>
public interface IStatistics
{
    /// <summary>
    /// Reads listening totals and the top artists, albums and tracks for the selected local days.
    /// </summary>
    Task<ListeningReport> ListeningAsync(ListeningPeriod period, CancellationToken token);

    /// <summary>
    /// Reads recommendation counters and popularity for the selected weeks and the latest baseline comparison.
    /// </summary>
    Task<RecommendationReport> RecommendationsAsync(RecommendationPeriod period, CancellationToken token);
}
