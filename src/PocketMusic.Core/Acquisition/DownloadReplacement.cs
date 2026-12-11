using PocketMusic.Core.DataSafety.Publishing;

namespace PocketMusic.Core.Acquisition;

/// <summary>
/// The target of a replacement candidate (<c>download_job.target_kind = 'replacement'</c>): the track, the version of its
/// primary file the candidate is meant to replace, and the kind the logical replacement journal records.
/// </summary>
/// <param name="TrackId">
/// The track that keeps its identity, history and playlists.
/// </param>
/// <param name="Expected">
/// The primary file (ID and SHA-256) captured when the candidate was queued.
/// </param>
/// <param name="SwapKind">
/// <see cref="FileSwapKind.Repair"/>, <see cref="FileSwapKind.Manual"/> or <see cref="FileSwapKind.Upgrade"/>.
/// </param>
public sealed record DownloadReplacement(long TrackId, FileSwapVersion Expected, FileSwapKind SwapKind)
{
    internal static string KindName(FileSwapKind kind) => kind switch
    {
        FileSwapKind.Repair => "repair",
        FileSwapKind.Manual => "manual",
        FileSwapKind.Upgrade => "upgrade",
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, "Only downloads become replacement candidates."),
    };

    internal static FileSwapKind ParseKind(string kind) => kind switch
    {
        "repair" => FileSwapKind.Repair,
        "manual" => FileSwapKind.Manual,
        "upgrade" => FileSwapKind.Upgrade,
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, "Unknown replacement kind."),
    };
}

/// <summary>
/// What the cheap check of a replacement target found, without the network and without reading the file.
/// </summary>
public enum ReplacementTargetState
{
    /// <summary>
    /// The track is active and its primary file is still the expected version.
    /// </summary>
    Current,

    /// <summary>
    /// The primary file changed (a manual replacement, another replacement, an edit of the file).
    /// </summary>
    Changed,

    /// <summary>
    /// The track went to the trash or was deleted.
    /// </summary>
    Removed,

    /// <summary>
    /// The track and its primary file ID are as expected, but the index holds no digest of the file (the scanner cleared it):
    /// the bytes must be read before a request to the source.
    /// </summary>
    Unverified,
}
