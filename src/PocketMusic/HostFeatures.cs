namespace PocketMusic;

/// <summary>
/// What the interface may offer on this device. A phone registers nothing: everything is offered there.
/// </summary>
/// <param name="IsPhone">
/// Whether the app runs on a phone. Elsewhere there is no car, no widget, no jobs of the system, no mobile network and no shared
/// storage with permissions, and the rows about them are not shown.
/// </param>
/// <param name="PlaysNetworkTracks">
/// Whether the queue can hold tracks that are not in the collection.
/// </param>
/// <param name="HasExtractor">
/// Whether links can be opened and tracks downloaded.
/// </param>
/// <param name="AnalyzesMusic">
/// Whether the sound of the library is analyzed: loudness, tempo, voice, copies of one recording, damaged files.
/// </param>
public sealed record HostFeatures(bool IsPhone = true, bool PlaysNetworkTracks = true, bool HasExtractor = true, bool AnalyzesMusic = true)
{
    /// <summary>
    /// The features of the running app.
    /// </summary>
    public static HostFeatures Current { get; set; } = new();
}
