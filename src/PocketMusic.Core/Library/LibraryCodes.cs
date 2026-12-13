namespace PocketMusic.Core.Library;

/// <summary>
/// Diagnostic codes written to the log as the structured property <c>Code</c>.
/// </summary>
public static class LibraryCodes
{
    /// <summary>
    /// The file's format is recognised but not supported (WAV, WMA, ALAC, Ogg FLAC...).
    /// </summary>
    public const string Unsupported = "LIB-UNSUPPORTED";

    /// <summary>
    /// The file's format is not recognised (damaged, cut short or not audio).
    /// </summary>
    public const string Unreadable = "LIB-UNREADABLE";

    /// <summary>
    /// The format is supported but the tags do not parse; the file is indexed as untagged.
    /// </summary>
    public const string TagsUnreadable = "LIB-TAGS-UNREADABLE";

    /// <summary>
    /// A cover image does not decode.
    /// </summary>
    public const string ArtworkBad = "LIB-ART-BAD";

    /// <summary>
    /// A track's files could not be deleted when its time in the trash ran out.
    /// </summary>
    public const string PurgeFailed = "LIB-PURGE-FAIL";

    /// <summary>
    /// <c>Music/PocketMusic/Library</c> or <c>Inbox</c> could not be created.
    /// </summary>
    public const string FolderFailed = "LIB-FOLDER-FAIL";

    /// <summary>
    /// A file appeared in <c>Inbox/</c> and waits for the publication.
    /// </summary>
    public const string InboxWaiting = "LIB-INBOX-WAIT";

    /// <summary>
    /// Folder observation could not cover the whole tree; only the roots are observed.
    /// </summary>
    public const string WatchLimited = "LIB-WATCH-LIMITED";
}
