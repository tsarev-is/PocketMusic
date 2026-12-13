namespace PocketMusic.Core.Lyrics;

/// <summary>
/// How the search for the lyrics of a recording stands (<c>lyrics.outcome</c>).
/// </summary>
public enum LyricsOutcome
{
    /// <summary>
    /// Nobody looked yet: no text in the tags, and LRCLIB was not asked (or is switched off).
    /// </summary>
    Unchecked,

    /// <summary>
    /// Synchronized lyrics are stored.
    /// </summary>
    Synced,

    /// <summary>
    /// Plain lyrics are stored.
    /// </summary>
    Plain,

    /// <summary>
    /// LRCLIB marks the recording as instrumental: it is not a track without lyrics.
    /// </summary>
    Instrumental,

    /// <summary>
    /// LRCLIB does not know the recording; it is asked again after the recheck period or when the tags change.
    /// </summary>
    None,

    /// <summary>
    /// LRCLIB did not answer; the recording is asked about again in a later portion. Not the same as «текста нет».
    /// </summary>
    Unavailable,
}

/// <summary>
/// The text form of <see cref="LyricsOutcome"/> in the database.
/// </summary>
public static class LyricsOutcomes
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
    public static string Name(LyricsOutcome outcome) => outcome switch
    {
        LyricsOutcome.Synced => "synced",
        LyricsOutcome.Plain => "plain",
        LyricsOutcome.Instrumental => "instrumental",
        LyricsOutcome.None => "none",
        LyricsOutcome.Unavailable => "unavailable",
        _ => "unchecked",
    };

    /// <summary>
    /// Reads the stored value.
    /// </summary>
    /// <param name="name">
    /// The stored text.
    /// </param>
    /// <returns>
    /// The outcome; <see cref="LyricsOutcome.Unchecked"/> for an unknown text.
    /// </returns>
    public static LyricsOutcome Parse(string? name) => name switch
    {
        "synced" => LyricsOutcome.Synced,
        "plain" => LyricsOutcome.Plain,
        "instrumental" => LyricsOutcome.Instrumental,
        "none" => LyricsOutcome.None,
        "unavailable" => LyricsOutcome.Unavailable,
        _ => LyricsOutcome.Unchecked,
    };
}

/// <summary>
/// What is known about the lyrics of a track.
/// </summary>
/// <param name="Outcome">
/// How the search stands.
/// </param>
/// <param name="Text">
/// The lyrics; <see langword="null"/> unless the outcome is <see cref="LyricsOutcome.Synced"/> or <see cref="LyricsOutcome.Plain"/>.
/// </param>
/// <param name="Source">
/// Where the row came from: <c>tag</c> or <c>lrclib</c>; <see langword="null"/> without a row.
/// </param>
public sealed record LyricsState(LyricsOutcome Outcome, LyricsText? Text = null, string? Source = null)
{
    /// <summary>
    /// Gets the state of a recording nobody looked at.
    /// </summary>
    public static LyricsState Unchecked { get; } = new(LyricsOutcome.Unchecked);

    /// <summary>
    /// Gets whether there is a text to show.
    /// </summary>
    public bool HasText => Text is { Exists: true };
}
