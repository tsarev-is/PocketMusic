using PocketMusic.Core.DataSafety.Backup;
using PocketMusic.Core.DataSafety.Crypto;

namespace PocketMusic.Core.DataSafety.Restore;

/// <summary>
/// Stages of a restore.
/// </summary>
public enum RestoreStage
{
    /// <summary>
    /// Unpacking the open part.
    /// </summary>
    Unpacking,

    /// <summary>
    /// Opening the private part with the key.
    /// </summary>
    Decrypting,

    /// <summary>
    /// Bringing the database to the current schema.
    /// </summary>
    Migrating,

    /// <summary>
    /// Binding the rows of files to the files on the phone.
    /// </summary>
    Binding,

    /// <summary>
    /// Replacing the library database.
    /// </summary>
    Switching,
}

/// <summary>
/// How far a restore has got.
/// </summary>
/// <param name="Stage">
/// What is going on.
/// </param>
/// <param name="Fraction">
/// Share of the work done, 0 to 1.
/// </param>
public readonly record struct RestoreProgress(RestoreStage Stage, double Fraction);

/// <summary>
/// What a restore build ended with.
/// </summary>
public enum RestoreStatus
{
    /// <summary>
    /// The new database is ready.
    /// </summary>
    Ready,

    /// <summary>
    /// «Неверный пароль»: nothing was created, nothing changed.
    /// </summary>
    WrongPassword,

    /// <summary>
    /// The private part needs the password: this phone has no key for it.
    /// </summary>
    PasswordRequired,

    /// <summary>
    /// «Копия повреждена».
    /// </summary>
    Corrupt,

    /// <summary>
    /// «Копия сделана более новой версией PocketMusic».
    /// </summary>
    NewerVersion,

    /// <summary>
    /// A read or write error; the current database is untouched.
    /// </summary>
    Failed,
}

/// <summary>
/// What the binding of file rows did.
/// </summary>
/// <param name="Kept">
/// Rows whose file is at the stored path with the stored size.
/// </param>
/// <param name="Moved">
/// Rows whose file was found at another path by its hash (the track keeps its ID).
/// </param>
/// <param name="Missing">
/// Rows without a file: marked missing.
/// </param>
public sealed record BindResult(int Kept, int Moved, int Missing);

/// <summary>
/// Result of building the restored database.
/// </summary>
/// <param name="Status">
/// How it ended.
/// </param>
/// <param name="DatabasePath">
/// The new database (<c>library.restore.db</c>) when <paramref name="Status"/> is <see cref="RestoreStatus.Ready"/>.
/// </param>
/// <param name="Binding">
/// What the binding did.
/// </param>
/// <param name="HistoryRestored">
/// Whether the private part was read.
/// </param>
/// <param name="DataKey">
/// The data key of the private part, to be made this phone's key after the switch; the caller wipes it.
/// </param>
/// <param name="Wrap">
/// The password wrap that goes with <paramref name="DataKey"/>.
/// </param>
public sealed record RestoreBuildResult(
    RestoreStatus Status,
    string? DatabasePath = null,
    BindResult? Binding = null,
    bool HistoryRestored = false,
    byte[]? DataKey = null,
    PasswordWrapBlock? Wrap = null);

/// <summary>
/// What the owner sees before restoring a snapshot.
/// </summary>
/// <param name="Snapshot">
/// The snapshot.
/// </param>
/// <param name="CreatedAt">
/// Date of the snapshot.
/// </param>
/// <param name="Tracks">
/// Tracks in the snapshot.
/// </param>
/// <param name="Playlists">
/// Playlists in the snapshot.
/// </param>
/// <param name="Files">
/// Files of tracks in the snapshot (M of «найдено на диске N из M»).
/// </param>
/// <param name="FoundOnDisk">
/// Of those, files that are at their stored path now (N).
/// </param>
/// <param name="HasPrivatePart">
/// Whether a whole private part is there (history can be restored).
/// </param>
/// <param name="OpenPartOnly">
/// Whether listening and search history will not be restored: the private part is missing, damaged or was off.
/// </param>
/// <param name="ReplacesLibrary">
/// Whether the library of this phone has tracks that the restore replaces.
/// </param>
public sealed record RestorePreview(
    SnapshotEntry Snapshot,
    DateTimeOffset CreatedAt,
    int Tracks,
    int Playlists,
    int Files,
    int FoundOnDisk,
    bool HasPrivatePart,
    bool OpenPartOnly,
    bool ReplacesLibrary);
