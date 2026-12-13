using PocketMusic.Core.Search.Matching;

namespace PocketMusic.Core.NetworkTracks;

/// <summary>
/// How a track outside the collection is named. In memory it has a negative number where a library track has <c>track.id</c> and
/// <c>recording.id</c> (<c>-network_track.num</c>), so a queue and a ranking hold both kinds side by side. What is stored for longer than
/// the process, and what goes to the player, is the stable ID <c>Source:Id</c>.
/// </summary>
public static class NetworkTrackIds
{
    /// <summary>
    /// The beginning of the address a network track has in place of a file path.
    /// </summary>
    public const string UriPrefix = "pmnet://track/";

    /// <summary>
    /// The beginning of the media ID of a network track in the player.
    /// </summary>
    public const string MediaPrefix = "net:";

    /// <summary>
    /// Whether a track number stands for a track outside the collection.
    /// </summary>
    /// <param name="trackId">
    /// The number from a queue entry or a candidate.
    /// </param>
    /// <returns>
    /// <see langword="true"/> for a network track.
    /// </returns>
    public static bool IsNetwork(long trackId) => trackId < 0;

    /// <summary>
    /// The address of a track for the player. The address of the stream itself is found when the player opens it.
    /// </summary>
    /// <param name="id">
    /// The stable ID.
    /// </param>
    /// <returns>
    /// The address.
    /// </returns>
    public static string UriOf(string id) => UriPrefix + Uri.EscapeDataString(id);

    /// <summary>
    /// Reads the stable ID back from an address.
    /// </summary>
    /// <param name="uri">
    /// The address or the path of a track.
    /// </param>
    /// <returns>
    /// The ID, or <see langword="null"/> for a file.
    /// </returns>
    public static string? IdOf(string? uri) => uri?.StartsWith(UriPrefix, StringComparison.Ordinal) == true ? Uri.UnescapeDataString(uri[UriPrefix.Length..]) : null;

    /// <summary>
    /// Whether a copy can be played by a stream in the radio and the mixes: only YouTube Music and YouTube have a resolver for it.
    /// </summary>
    internal static bool IsSupported(string source) => source is "YouTubeMusic" or "YouTube";

    /// <summary>
    /// The value of <c>recording.version</c> for a version read from a title, so that the filters of the recommendations apply.
    /// </summary>
    internal static string VersionCode(RecordingVersion version) =>
        version.HasFlag(RecordingVersion.Live) ? "live"
        : version.HasFlag(RecordingVersion.Remix) ? "remix"
        : version.HasFlag(RecordingVersion.Cover) || version.HasFlag(RecordingVersion.Tribute) || version.HasFlag(RecordingVersion.Lullaby) ? "cover"
        : version.HasFlag(RecordingVersion.Karaoke) ? "karaoke"
        : version.HasFlag(RecordingVersion.Altered) ? "sped"
        : version.HasFlag(RecordingVersion.Instrumental) ? "instrumental"
        : version.HasFlag(RecordingVersion.Remaster) ? "remaster"
        : version == RecordingVersion.Original ? "original" : "unknown";
}
