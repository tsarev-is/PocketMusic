using PocketMusic.Core.DataSafety.Crypto;

namespace PocketMusic.Core.DataSafety.Backup;

/// <summary>
/// The two parts of a snapshot.
/// </summary>
public enum SnapshotPart
{
    /// <summary>
    /// <c>library-&lt;date&gt;.pmbak</c>.
    /// </summary>
    Open,

    /// <summary>
    /// <c>private-&lt;date&gt;.pmenc</c>.
    /// </summary>
    Private,
}

/// <summary>
/// Codes of the status of a backup part (<c>backup_status.last_error_code</c>).
/// </summary>
public static class BackupCodes
{
    /// <summary>
    /// «Нет доступа к файлам».
    /// </summary>
    public const string NoAccess = "no_access";

    /// <summary>
    /// «Не хватает места».
    /// </summary>
    public const string NoSpace = "no_space";

    /// <summary>
    /// «Нужен пароль закрытой копии».
    /// </summary>
    public const string NeedPassword = "need_password";

    /// <summary>
    /// «Ошибка записи».
    /// </summary>
    public const string IoError = "io_error";

    /// <summary>
    /// «Выключена».
    /// </summary>
    public const string Disabled = "disabled";
}

/// <summary>
/// What a part file looks like after the check.
/// </summary>
public enum PartStatus
{
    /// <summary>
    /// The file is whole.
    /// </summary>
    Ok,

    /// <summary>
    /// «Копия повреждена».
    /// </summary>
    Corrupt,

    /// <summary>
    /// «Копия сделана более новой версией PocketMusic».
    /// </summary>
    NewerVersion,

    /// <summary>
    /// The storage did not give the file just now: that says nothing about its content.
    /// </summary>
    Unreadable,
}

/// <summary>
/// The header of a part file.
/// </summary>
/// <param name="Part">
/// Which part the file is.
/// </param>
/// <param name="Id">
/// ID of the snapshot (UUIDv7), the same in both parts.
/// </param>
/// <param name="CreatedAt">
/// Time of the snapshot, UTC.
/// </param>
/// <param name="UserVersion">
/// Schema version of the database inside.
/// </param>
/// <param name="Tracks">
/// Tracks in the snapshot.
/// </param>
/// <param name="Playlists">
/// Playlists of the owner in the snapshot.
/// </param>
/// <param name="Files">
/// Files of tracks in the snapshot.
/// </param>
/// <param name="PrivateExpected">
/// Open part only: the private part was switched on, so the pair is complete only with it.
/// </param>
/// <param name="PayloadLength">
/// Open part only: length of the compressed database after the header.
/// </param>
/// <param name="PayloadSha256">
/// Open part only: SHA-256 of that payload.
/// </param>
/// <param name="BlockSize">
/// Private part only: size of a plain block.
/// </param>
/// <param name="NoncePrefix">
/// Private part only: the 8 random bytes that start every nonce.
/// </param>
/// <param name="Wrap">
/// Private part only: the data key wrapped by the owner's password.
/// </param>
/// <param name="NewerFormat">
/// The file was written by a newer version of the app: only the ID and the time were read.
/// </param>
/// <param name="PrivateSha256">
/// Open part only: SHA-256 of the whole private part of the pair, so that the pair can be checked without a key.
/// </param>
public sealed record PartHeader(
    SnapshotPart Part,
    string Id,
    DateTimeOffset CreatedAt,
    int UserVersion,
    int Tracks,
    int Playlists,
    int Files,
    bool PrivateExpected = false,
    long PayloadLength = 0,
    string? PayloadSha256 = null,
    int BlockSize = 0,
    byte[]? NoncePrefix = null,
    PasswordWrapBlock? Wrap = null,
    bool NewerFormat = false,
    string? PrivateSha256 = null);

/// <summary>
/// One part file found in <c>.backup/</c>.
/// </summary>
/// <param name="Path">
/// Absolute path.
/// </param>
/// <param name="Part">
/// Which part the file is.
/// </param>
/// <param name="Status">
/// Result of the check.
/// </param>
/// <param name="Header">
/// The header, or <see langword="null"/> when it cannot be read.
/// </param>
/// <param name="CreatedAt">
/// Time from the header, or from the file name when the header is unreadable.
/// </param>
public sealed record PartInfo(string Path, SnapshotPart Part, PartStatus Status, PartHeader? Header, DateTimeOffset CreatedAt)
{
    public long? SizeBytes { get; init; }

    /// <summary>
    /// Whether the part can be restored.
    /// </summary>
    public bool IsOk => Status == PartStatus.Ok;
}

/// <summary>
/// The parts of one snapshot that were found.
/// </summary>
/// <param name="Id">
/// ID of the snapshot.
/// </param>
/// <param name="CreatedAt">
/// Time of the snapshot.
/// </param>
/// <param name="Open">
/// The open part, if any.
/// </param>
/// <param name="Private">
/// The private part, if any.
/// </param>
public sealed record SnapshotEntry(string Id, DateTimeOffset CreatedAt, PartInfo? Open, PartInfo? Private)
{
    /// <summary>
    /// Whether the open part says the private part belongs to the pair.
    /// </summary>
    public bool PrivateExpected => Open?.Header?.PrivateExpected ?? Private is not null;

    /// <summary>
    /// A good pair: a whole open part and, when the private part was switched on, a whole private part with the same ID.
    /// With the private part off, the open part alone is a good pair.
    /// </summary>
    public bool IsGoodPair => Open is { IsOk: true } && (!PrivateExpected || Private is { IsOk: true });

    /// <summary>
    /// Whether the snapshot holds a collection: the one of an empty library has nothing worth a restore.
    /// </summary>
    public bool HasTracks => Open?.Header is { Tracks: > 0 };
}

/// <summary>
/// How far a snapshot or a restore has got.
/// </summary>
/// <param name="Stage">
/// What is going on.
/// </param>
/// <param name="Fraction">
/// Share of the work done, 0 to 1.
/// </param>
public readonly record struct BackupProgress(BackupStage Stage, double Fraction);

/// <summary>
/// Stages of a snapshot.
/// </summary>
public enum BackupStage
{
    /// <summary>
    /// Checking access and space.
    /// </summary>
    Preparing,

    /// <summary>
    /// Building the open part.
    /// </summary>
    OpenPart,

    /// <summary>
    /// Building and encrypting the private part.
    /// </summary>
    PrivatePart,

    /// <summary>
    /// Writing and checking the files.
    /// </summary>
    Writing,

    /// <summary>
    /// Playlists and old snapshots.
    /// </summary>
    Finishing,
}

/// <summary>
/// One part's outcome in a snapshot.
/// </summary>
/// <param name="Written">
/// Whether the part was written and checked.
/// </param>
/// <param name="ErrorCode">
/// <see cref="BackupCodes"/> value when it was not.
/// </param>
/// <param name="Path">
/// The file, when written.
/// </param>
public sealed record PartOutcome(bool Written, string? ErrorCode = null, string? Path = null);

/// <summary>
/// Result of a snapshot.
/// </summary>
/// <param name="SnapshotId">
/// ID of the snapshot.
/// </param>
/// <param name="Open">
/// The open part.
/// </param>
/// <param name="Private">
/// The private part.
/// </param>
public sealed record SnapshotResult(string SnapshotId, PartOutcome Open, PartOutcome Private)
{
    /// <summary>
    /// Whether the snapshot is a good pair: the open part is written and the private part is written or switched off.
    /// </summary>
    public bool IsGoodPair => Open.Written && (Private.Written || Private.ErrorCode == BackupCodes.Disabled);
}

/// <summary>
/// The status of one part for the settings screen.
/// </summary>
/// <param name="Part">
/// Which part.
/// </param>
/// <param name="LastSuccessAt">
/// Time of the last successful write.
/// </param>
/// <param name="LastAttemptAt">
/// Time of the last attempt.
/// </param>
/// <param name="ErrorCode">
/// <see cref="BackupCodes"/> value of the last attempt, or <see langword="null"/> when it succeeded.
/// </param>
public sealed record BackupPartStatus(SnapshotPart Part, DateTimeOffset? LastSuccessAt, DateTimeOffset? LastAttemptAt, string? ErrorCode);

/// <summary>
/// A part file is damaged.
/// </summary>
public sealed class BackupCorruptException : Exception
{
    /// <summary>
    /// Creates the exception.
    /// </summary>
    /// <param name="message">
    /// What is wrong.
    /// </param>
    public BackupCorruptException(string message)
        : base(message)
    {
    }
}

/// <summary>
/// A part file was written by a newer version of the app.
/// </summary>
public sealed class BackupTooNewException : Exception
{
    /// <summary>
    /// Creates the exception.
    /// </summary>
    public BackupTooNewException()
        : base("The backup was made by a newer version of PocketMusic.")
    {
    }
}
