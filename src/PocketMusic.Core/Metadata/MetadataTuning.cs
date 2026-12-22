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
    /// Gets how long a cover the archive refused is left alone: the refusal may come from the network of the moment.
    /// </summary>
    public TimeSpan RefusedCoverTtl { get; init; } = TimeSpan.FromHours(6);

    /// <summary>
    /// Gets how long the service that did not answer is left alone by the rest of a portion.
    /// </summary>
    public TimeSpan UnavailableBackoff { get; init; } = TimeSpan.FromMinutes(2);

    /// <summary>
    /// Gets the largest cover that is taken.
    /// </summary>
    public long MaxCoverBytes { get; init; } = 16L * 1024 * 1024;

    /// <summary>
    /// Gets the least time between two requests to a service of lyrics. LRCLIB allows an app that names itself about 90 requests a minute.
    /// </summary>
    public TimeSpan LyricsRequestInterval { get; init; } = TimeSpan.FromMilliseconds(700);

    /// <summary>
    /// Gets the longest pause LRCLIB may ask for that is waited out at once; after a longer one the track is asked about later.
    /// </summary>
    public TimeSpan LyricsLongestWait { get; init; } = TimeSpan.FromSeconds(10);

    /// <summary>
    /// Gets how long one request to LRCLIB may take.
    /// </summary>
    public TimeSpan LyricsRequestTimeout { get; init; } = TimeSpan.FromSeconds(10);

    /// <summary>
    /// Gets how far the duration of the lyrics may be from the duration of the track for the synchronized text to be taken.
    /// </summary>
    public TimeSpan LyricsDurationTolerance { get; init; } = TimeSpan.FromSeconds(2);

    /// <summary>
    /// Gets how long «текста нет» stands before LRCLIB is asked about the recording again on its own.
    /// </summary>
    public TimeSpan LyricsRecheckAfter { get; init; } = TimeSpan.FromDays(30);

    /// <summary>
    /// Gets the pause after the first «сервис недоступен» of LRCLIB for a recording; every next one doubles it.
    /// </summary>
    public TimeSpan LyricsRetryPause { get; init; } = TimeSpan.FromHours(1);

    /// <summary>
    /// Gets the longest pause after «сервис недоступен» of LRCLIB.
    /// </summary>
    public TimeSpan LyricsRetryPauseLimit { get; init; } = TimeSpan.FromHours(24);

    /// <summary>
    /// Gets how long the credits of a recording are current; older ones are shown until they are refreshed.
    /// </summary>
    public TimeSpan CreditsTtl { get; init; } = TimeSpan.FromDays(30);
}
