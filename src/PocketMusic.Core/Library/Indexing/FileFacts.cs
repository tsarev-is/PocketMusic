using PocketMusic.Core.Library.Tags;

namespace PocketMusic.Core.Library.Indexing;

/// <summary>
/// Where a file came from (<c>provenance.source</c>).
/// </summary>
public enum ProvenanceSource
{
    /// <summary>
    /// Found by the scanner in <c>Library/</c>.
    /// </summary>
    LocalScan,

    /// <summary>
    /// Taken from <c>Inbox/</c>.
    /// </summary>
    Inbox,

    /// <summary>
    /// Received through the system «Поделиться».
    /// </summary>
    Share,

    /// <summary>
    /// Chosen with «Добавить файлы».
    /// </summary>
    Picker,

    /// <summary>
    /// Moved from a folder found on the phone.
    /// </summary>
    FolderMove,

    /// <summary>
    /// Copied from a folder found on the phone.
    /// </summary>
    FolderCopy,

    /// <summary>
    /// Downloaded by the app.
    /// </summary>
    Download,
}

/// <summary>
/// Origin of a file, written once when the file is first indexed.
/// </summary>
/// <param name="Source">
/// Where the file came from.
/// </param>
/// <param name="SourceId">
/// Identifier of the item in the source.
/// </param>
/// <param name="Url">
/// Address of the item in the source.
/// </param>
public sealed record Provenance(ProvenanceSource Source, string? SourceId = null, string? Url = null)
{
    /// <summary>
    /// A file found by the scanner.
    /// </summary>
    public static Provenance LocalScan { get; } = new(ProvenanceSource.LocalScan);

    internal string SourceName => Source switch
    {
        ProvenanceSource.LocalScan => "local_scan",
        ProvenanceSource.Inbox => "inbox",
        ProvenanceSource.Share => "share",
        ProvenanceSource.Picker => "picker",
        ProvenanceSource.FolderMove => "folder_move",
        ProvenanceSource.FolderCopy => "folder_copy",
        _ => "download",
    };
}

/// <summary>
/// A cover image in a file's folder (<c>cover</c>, <c>folder</c> or <c>front</c> with <c>.jpg</c>, <c>.jpeg</c>, <c>.png</c>).
/// </summary>
/// <param name="Path">
/// Absolute path of the image.
/// </param>
/// <param name="Artwork">
/// Hash, format and size of the image.
/// </param>
public sealed record FolderArtwork(string Path, ArtworkFacts Artwork);

/// <summary>
/// File-system facts of a file to index.
/// </summary>
/// <param name="Path">
/// Absolute path in <c>Library/</c>.
/// </param>
/// <param name="Size">
/// Size in bytes.
/// </param>
/// <param name="MtimeMs">
/// Last write time, Unix milliseconds.
/// </param>
/// <param name="Container">
/// Container and codec as sniffed.
/// </param>
/// <param name="FolderArtwork">
/// Cover image of the file's folder, if any.
/// </param>
public sealed record FileFacts(string Path, long Size, long MtimeMs, SniffResult Container, FolderArtwork? FolderArtwork = null);

/// <summary>
/// One file to index.
/// </summary>
/// <param name="Facts">
/// File-system facts.
/// </param>
/// <param name="Tags">
/// Tags read from the file.
/// </param>
/// <param name="Sha256">
/// SHA-256 of the content when known.
/// </param>
/// <param name="Provenance">
/// Where the file came from.
/// </param>
/// <param name="ReplacesFileId">
/// A known file row that moved to <see cref="FileFacts.Path"/> (found by the scanner); its ID and tracks are kept.
/// </param>
/// <param name="VanishedFileIds">
/// Files the running scan found gone (not yet marked missing): their tracks are not copy targets.
/// </param>
/// <param name="KeepTrack">
/// The tags are an identification of the very track the file belongs to: the track keeps the file and is updated in place, even when it has other copies.
/// </param>
public sealed record IndexRequest(
    FileFacts Facts,
    TagSnapshot Tags,
    string? Sha256,
    Provenance Provenance,
    long? ReplacesFileId = null,
    IReadOnlyCollection<long>? VanishedFileIds = null,
    bool KeepTrack = false)
{
    internal string? ReleaseSourceKey { get; init; }

    /// <summary>
    /// Whether a new file becomes a track of its own also when its names are those of another one.
    /// </summary>
    internal bool IsOwnTrack { get; init; }
}

/// <summary>
/// What indexing did with a file.
/// </summary>
public enum IndexOutcomeKind
{
    /// <summary>
    /// A new track was created.
    /// </summary>
    NewTrack,

    /// <summary>
    /// The file became another copy of an existing track.
    /// </summary>
    Copy,

    /// <summary>
    /// An indexed file changed and its track was updated.
    /// </summary>
    Updated,

    /// <summary>
    /// A known file moved or came back; its track kept its ID.
    /// </summary>
    Redirected,
}

/// <summary>
/// Result of indexing one file.
/// </summary>
/// <param name="FileId">
/// ID of the file row.
/// </param>
/// <param name="TrackId">
/// ID of the track the file belongs to.
/// </param>
/// <param name="Kind">
/// What happened.
/// </param>
public sealed record IndexOutcome(long FileId, long? TrackId, IndexOutcomeKind Kind)
{
    /// <summary>
    /// The tracks left without a file: another recording took the place of theirs.
    /// </summary>
    internal IReadOnlyList<long> Displaced { get; init; } = [];

    /// <summary>
    /// The tracks that left the trash: their file is not the one that was sent there.
    /// </summary>
    internal IReadOnlyList<long> Restored { get; init; } = [];
}
