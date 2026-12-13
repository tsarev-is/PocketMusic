namespace PocketMusic.Core.Library.Import;

/// <summary>
/// Where an import batch comes from (<c>import_batch.origin</c>).
/// </summary>
public enum ImportOrigin
{
    /// <summary>
    /// The system «Поделиться».
    /// </summary>
    Share,

    /// <summary>
    /// «Добавить файлы».
    /// </summary>
    Picker,

    /// <summary>
    /// A folder found on the phone, moved into the collection.
    /// </summary>
    FirstRunMove,

    /// <summary>
    /// A folder found on the phone, copied into the collection.
    /// </summary>
    FirstRunCopy,
}

/// <summary>
/// What an item is (<c>import_item.kind</c>); known once its first bytes have been looked at.
/// </summary>
public enum ImportKind
{
    /// <summary>
    /// Not looked at yet, or not a supported file.
    /// </summary>
    Other,

    /// <summary>
    /// A supported audio file.
    /// </summary>
    Audio,

    /// <summary>
    /// A ZIP archive.
    /// </summary>
    Zip,

    /// <summary>
    /// An image (a cover from an archive).
    /// </summary>
    Image,
}

/// <summary>
/// State of an item (<c>import_item.state</c>).
/// </summary>
public enum ImportItemState
{
    /// <summary>
    /// The data is being copied into staging.
    /// </summary>
    Receiving,

    /// <summary>
    /// The data is in staging (or at its source) and waits in the queue.
    /// </summary>
    Staged,

    /// <summary>
    /// The queue stopped: «Доступ ко всем файлам» is missing.
    /// </summary>
    WaitingAccess,

    /// <summary>
    /// An archive is being unpacked.
    /// </summary>
    Extracting,

    /// <summary>
    /// The file is in the publication protocol.
    /// </summary>
    Publishing,

    /// <summary>
    /// Imported.
    /// </summary>
    Done,

    /// <summary>
    /// The same bytes were already waiting in staging: no second copy.
    /// </summary>
    Duplicate,

    /// <summary>
    /// The same bytes were already published: no second file and no second track.
    /// </summary>
    AlreadyInLibrary,

    /// <summary>
    /// Left out on purpose (not audio, a format the library does not take).
    /// </summary>
    Skipped,

    /// <summary>
    /// Not imported; <see cref="ImportItem.Reason"/> tells why.
    /// </summary>
    Failed,
}

/// <summary>
/// Reasons of failed, skipped and warned items (<c>import_item.reason</c>).
/// </summary>
public static class ImportReasons
{
    /// <summary>
    /// A format the library does not accept: «Формат не поддерживается».
    /// </summary>
    public const string UnsupportedFormat = "unsupported_format";

    /// <summary>
    /// The file is damaged: «Файл повреждён или не читается».
    /// </summary>
    public const string Unreadable = "unreadable";

    /// <summary>
    /// Not enough space: «Не хватает места».
    /// </summary>
    public const string NoSpace = "no_space";

    /// <summary>
    /// The data could not be received: «Не удалось получить файл».
    /// </summary>
    public const string ReceiveFailed = "receive_failed";

    /// <summary>
    /// The source is gone: «Файл не найден».
    /// </summary>
    public const string SourceMissing = "source_missing";

    /// <summary>
    /// The publication lost the file: «Файл потерян при импорте».
    /// </summary>
    public const string Lost = "lost";

    /// <summary>
    /// The file is a better copy of a track of the library and waits for the owner's choice in «Нужна проверка».
    /// </summary>
    public const string HeldForReplacement = "held_for_replacement";

    /// <summary>
    /// The archive cannot be read: «Архив повреждён».
    /// </summary>
    public const string ZipCorrupt = "zip_corrupt";

    /// <summary>
    /// The archive is protected by a password: «Архив защищён паролем».
    /// </summary>
    public const string ZipEncrypted = "zip_encrypted";

    /// <summary>
    /// The archive is over the limits: «Архив превышает ограничения».
    /// </summary>
    public const string ZipLimits = "zip_limits";

    /// <summary>
    /// The track is published but the moved source stays: «Исходный файл не удалён».
    /// </summary>
    public const string SourceNotRemoved = "source_not_removed";

    /// <summary>
    /// The bytes are already in the collection: «Уже в коллекции».
    /// </summary>
    public const string AlreadyInLibrary = "already_in_library";

    /// <summary>
    /// An entry of an archive that is neither audio nor a cover: skipped.
    /// </summary>
    public const string NotAudio = "not_audio";

    /// <summary>
    /// An archive inside an archive: skipped.
    /// </summary>
    public const string NestedArchive = "nested_archive";

    /// <summary>
    /// An archive entry with a path that leads out of staging: skipped.
    /// </summary>
    public const string UnsafePath = "unsafe_path";
}

/// <summary>
/// One row of <c>import_item</c>.
/// </summary>
/// <param name="Id">
/// Item ID.
/// </param>
/// <param name="BatchId">
/// The batch.
/// </param>
/// <param name="ParentId">
/// The archive the item was unpacked from.
/// </param>
/// <param name="DisplayName">
/// Name shown in the «Импорт» sheet.
/// </param>
/// <param name="SourceRef">
/// The <c>content://</c> address, or the path of a file found on the phone.
/// </param>
/// <param name="StagingPath">
/// The app's private copy.
/// </param>
/// <param name="Sha256">
/// SHA-256 of the data once it is in staging.
/// </param>
/// <param name="Size">
/// Size in bytes.
/// </param>
/// <param name="Kind">
/// What the item is.
/// </param>
/// <param name="State">
/// Where the item is.
/// </param>
/// <param name="Reason">
/// Why a failed or skipped item is not imported, or the warning of a done one.
/// </param>
/// <param name="Detail">
/// Text that goes with the reason.
/// </param>
/// <param name="PublishJobId">
/// The journal row of the publication.
/// </param>
/// <param name="TrackId">
/// The track of the imported file.
/// </param>
public sealed record ImportItem(
    long Id,
    long BatchId,
    long? ParentId,
    string DisplayName,
    string SourceRef,
    string? StagingPath,
    string? Sha256,
    long? Size,
    ImportKind Kind,
    ImportItemState State,
    string? Reason,
    string? Detail,
    long? PublishJobId,
    long? TrackId)
{
    /// <summary>
    /// The file the publication takes: the staging copy, or the original of a folder step.
    /// </summary>
    public string SourcePath => StagingPath ?? SourceRef;

    /// <summary>
    /// Whether the item has reached an end (done, skipped, failed, a duplicate).
    /// </summary>
    public bool IsTerminal => State is ImportItemState.Done or ImportItemState.Duplicate or ImportItemState.AlreadyInLibrary
        or ImportItemState.Skipped or ImportItemState.Failed;
}

/// <summary>
/// One row of <c>import_batch</c>.
/// </summary>
/// <param name="Id">
/// Batch ID.
/// </param>
/// <param name="Origin">
/// Where it comes from.
/// </param>
/// <param name="CreatedAt">
/// Unix milliseconds.
/// </param>
/// <param name="Total">
/// Files counted by the progress strip.
/// </param>
/// <param name="Published">
/// Files imported or found in the collection.
/// </param>
/// <param name="Failed">
/// Files that failed.
/// </param>
/// <param name="ErrorsSeen">
/// Failed files the owner has already looked at.
/// </param>
/// <param name="Summarized">
/// Whether the summary of the finished batch was shown.
/// </param>
public sealed record ImportBatch(long Id, ImportOrigin Origin, long CreatedAt, int Total, int Published, int Failed, int ErrorsSeen, bool Summarized);

/// <summary>
/// A file offered to an import: a <c>content://</c> address and what the sender said about it.
/// </summary>
/// <param name="Reference">
/// The <c>content://</c> address, or a file path.
/// </param>
/// <param name="DisplayName">
/// Name of the file.
/// </param>
/// <param name="Size">
/// Size when the sender reports it.
/// </param>
public sealed record ImportSource(string Reference, string DisplayName, long? Size = null)
{
    internal long? InboxModified { get; init; }
}
