namespace PocketMusic.Core.Metadata.Enrichment;

/// <summary>
/// How the identification of a file stands (<c>enrichment_item.outcome</c>).
/// </summary>
public enum EnrichmentOutcome
{
    /// <summary>
    /// Waits for the next portion.
    /// </summary>
    Pending,

    /// <summary>
    /// The recording and the edition are known and their tags are applied.
    /// </summary>
    Found,

    /// <summary>
    /// The service did not answer; the file is tried again in a later portion. Not the same as «не найдено».
    /// </summary>
    Unavailable,

    /// <summary>
    /// No candidate reached the threshold; the tags stay as they were and the file is not searched again on its own.
    /// </summary>
    NotFound,

    /// <summary>
    /// Close candidates, or data that contradicts the MBID in the tags: the owner chooses.
    /// </summary>
    NeedsReview,

    /// <summary>
    /// MusicBrainz is switched off.
    /// </summary>
    Disabled,

    /// <summary>
    /// The owner keeps the tags as they are; the file is not enriched on its own.
    /// </summary>
    Kept,
}

/// <summary>
/// The text form of <see cref="EnrichmentOutcome"/> in the database.
/// </summary>
public static class EnrichmentOutcomes
{
    /// <summary>
    /// Gets the value stored in the database.
    /// </summary>
    /// <param name="outcome">
    /// The outcome.
    /// </param>
    /// <returns>
    /// The stored text.
    /// </returns>
    public static string Name(EnrichmentOutcome outcome) => outcome switch
    {
        EnrichmentOutcome.Found => "found",
        EnrichmentOutcome.Unavailable => "unavailable",
        EnrichmentOutcome.NotFound => "not_found",
        EnrichmentOutcome.NeedsReview => "needs_review",
        EnrichmentOutcome.Disabled => "disabled",
        EnrichmentOutcome.Kept => "kept",
        _ => "pending",
    };

    /// <summary>
    /// Reads the stored value.
    /// </summary>
    /// <param name="name">
    /// The stored text.
    /// </param>
    /// <returns>
    /// The outcome; <see cref="EnrichmentOutcome.Pending"/> for an unknown text.
    /// </returns>
    public static EnrichmentOutcome Parse(string? name) => name switch
    {
        "found" => EnrichmentOutcome.Found,
        "unavailable" => EnrichmentOutcome.Unavailable,
        "not_found" => EnrichmentOutcome.NotFound,
        "needs_review" => EnrichmentOutcome.NeedsReview,
        "disabled" => EnrichmentOutcome.Disabled,
        "kept" => EnrichmentOutcome.Kept,
        _ => EnrichmentOutcome.Pending,
    };

    /// <summary>
    /// Gets the coarse state that is mirrored into <c>file.enrichment_state</c>.
    /// </summary>
    /// <param name="outcome">
    /// The outcome.
    /// </param>
    /// <returns>
    /// <c>done</c>, <c>partial</c>, <c>failed</c> or <c>pending</c>.
    /// </returns>
    public static string CoarseState(EnrichmentOutcome outcome) => outcome switch
    {
        EnrichmentOutcome.Found or EnrichmentOutcome.Kept => "done",
        EnrichmentOutcome.NeedsReview => "partial",
        EnrichmentOutcome.NotFound => "failed",
        _ => "pending",
    };
}
