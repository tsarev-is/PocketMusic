namespace PocketMusic.Core.Metadata;

/// <summary>
/// Tuning constants of the metadata services.
/// </summary>
public sealed record MetadataTuning
{
    /// <summary>
    /// Gets the default values.
    /// </summary>
    public static MetadataTuning Default { get; } = new();

    /// <summary>
    /// Gets the least time between two requests to MusicBrainz.
    /// </summary>
    public TimeSpan RequestInterval { get; init; } = TimeSpan.FromSeconds(1);

    /// <summary>
    /// Gets the pauses before the repeats of a request that was answered with 503 or 429.
    /// </summary>
    public IReadOnlyList<TimeSpan> RetryPauses { get; init; } = [TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(4), TimeSpan.FromSeconds(8), TimeSpan.FromSeconds(16)];

    /// <summary>
    /// Gets how long one request may take.
    /// </summary>
    public TimeSpan RequestTimeout { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>
    /// Gets how long the release groups of an artist are kept.
    /// </summary>
    public TimeSpan ReleaseGroupsTtl { get; init; } = TimeSpan.FromDays(7);

    /// <summary>
    /// Gets how long the answer to a search is kept.
    /// </summary>
    public TimeSpan SearchTtl { get; init; } = TimeSpan.FromDays(30);

    /// <summary>
    /// Gets how long a recording or a release looked up by its MBID is kept.
    /// </summary>
    public TimeSpan EntityTtl { get; init; } = TimeSpan.FromDays(90);

    /// <summary>
    /// Gets how long the absence of a cover in the archive is remembered.
    /// </summary>
    public TimeSpan MissingCoverTtl { get; init; } = TimeSpan.FromDays(30);

    /// <summary>
    /// Gets how long the service that did not answer is left alone by the rest of a portion.
    /// </summary>
    public TimeSpan UnavailableBackoff { get; init; } = TimeSpan.FromMinutes(2);

    /// <summary>
    /// Gets the width in pixels of the cover that is asked for (<c>front-500</c>).
    /// </summary>
    public int CoverSize { get; init; } = 500;

    /// <summary>
    /// Gets the largest cover that is taken.
    /// </summary>
    public long MaxCoverBytes { get; init; } = 16L * 1024 * 1024;
}
