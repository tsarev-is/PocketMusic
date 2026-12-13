namespace PocketMusic.Core.Lyrics;

/// <summary>
/// Lyrics of a recording: plain text, synchronized LRC, or both.
/// </summary>
/// <param name="Plain">
/// Unsynchronized text.
/// </param>
/// <param name="SyncedLrc">
/// Synchronized lyrics as LRC.
/// </param>
public sealed record LyricsText(string? Plain, string? SyncedLrc)
{
    /// <summary>
    /// Gets whether there is anything to show.
    /// </summary>
    public bool Exists => !string.IsNullOrWhiteSpace(Plain) || !string.IsNullOrWhiteSpace(SyncedLrc);

    /// <summary>
    /// Gets whether the lyrics are synchronized.
    /// </summary>
    public bool IsSynced => !string.IsNullOrWhiteSpace(SyncedLrc);
}
