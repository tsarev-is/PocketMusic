using PocketMusic.Core.Search.Matching;

namespace PocketMusic.Core.Search.Online;

/// <summary>
/// The marks a card shows for the version of a recording.
/// </summary>
public static class VersionLabels
{
    private static readonly (RecordingVersion Flag, string Label)[] All =
    [
        (RecordingVersion.Live, "LIVE"),
        (RecordingVersion.Remix, "REMIX"),
        (RecordingVersion.Cover, "COVER"),
        (RecordingVersion.Acoustic, "ACOUSTIC"),
        (RecordingVersion.Remaster, "REMASTER"),
        (RecordingVersion.Instrumental, "INSTRUMENTAL"),
        (RecordingVersion.Karaoke, "KARAOKE"),
        (RecordingVersion.Altered, "SPED UP"),
        (RecordingVersion.Tribute, "TRIBUTE"),
        (RecordingVersion.Lullaby, "LULLABY"),
        (RecordingVersion.Piano, "PIANO"),
        (RecordingVersion.Acapella, "ACAPELLA"),
        (RecordingVersion.Demo, "DEMO"),
        (RecordingVersion.Extended, "EXTENDED"),
        (RecordingVersion.RadioEdit, "RADIO EDIT"),
    ];

    /// <summary>
    /// Gets the marks of a version.
    /// </summary>
    /// <param name="version">
    /// The version flags.
    /// </param>
    /// <returns>
    /// The marks in a fixed order; empty for the original.
    /// </returns>
    public static IReadOnlyList<string> Of(RecordingVersion version) => All.Where(a => version.HasFlag(a.Flag)).Select(a => a.Label).ToList();

    /// <summary>
    /// Gets the flags that have a mark, for the TalkBack text of the interface.
    /// </summary>
    /// <param name="version">
    /// The version flags.
    /// </param>
    /// <returns>
    /// The flags, one by one.
    /// </returns>
    public static IReadOnlyList<RecordingVersion> Flags(RecordingVersion version) => All.Where(a => version.HasFlag(a.Flag)).Select(a => a.Flag).ToList();
}
