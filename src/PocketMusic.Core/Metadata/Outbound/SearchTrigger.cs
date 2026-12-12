namespace PocketMusic.Core.Metadata.Outbound;

/// <summary>
/// The UI event that may authorize a search.
/// </summary>
public enum SearchTrigger
{
    /// <summary>
    /// The screen opened.
    /// </summary>
    ScreenOpened,

    /// <summary>
    /// Saved text was restored.
    /// </summary>
    TextRestored,

    /// <summary>
    /// The owner typed in the field.
    /// </summary>
    Typed,

    /// <summary>
    /// Text was pasted.
    /// </summary>
    Pasted,

    /// <summary>
    /// On-device recognition supplied text.
    /// </summary>
    VoiceResult,

    /// <summary>
    /// The owner submitted the query.
    /// </summary>
    Find,

    /// <summary>
    /// The owner chose to search the network.
    /// </summary>
    FindInNetwork,

    /// <summary>
    /// The owner chose to find an artist.
    /// </summary>
    FindArtist,

    /// <summary>
    /// A shared music link or an explicit tap on its card.
    /// </summary>
    MusicLink,
}
