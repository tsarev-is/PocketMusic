using System.Security.Cryptography;

namespace PocketMusic.Core.Platform;

/// <summary>
/// Size and modification time of a file, as the scanner compares them.
/// </summary>
/// <param name="Size">
/// Size in bytes.
/// </param>
/// <param name="MtimeMs">
/// Last write time, Unix milliseconds (UTC).
/// </param>
public readonly record struct FileStamp(long Size, long MtimeMs);

/// <summary>
/// A child path and its attributes returned together by a directory listing.
/// </summary>
/// <param name="Path">
/// Absolute child path.
/// </param>
/// <param name="IsDirectory">
/// Whether the child is a directory.
/// </param>
/// <param name="Stamp">
/// Size and modification time reported by storage.
/// </param>
public sealed record StorageEntry(string Path, bool IsDirectory, FileStamp Stamp);

/// <summary>
/// File operations of the publication protocol; the fakes of the tests inject failures at chosen steps.
/// </summary>
public interface IPublishFileSystem
{
    /// <summary>
    /// Settles any provider rename interrupted before its returned name was checked.
    /// </summary>
    void RecoverRename() { }

    /// <summary>
    /// Starts a directory ID cache scoped to one scan. Dispose it at the end of the pass.
    /// </summary>
    /// <returns>
    /// A disposable read scope, or null for a file system without a per-pass cache.
    /// </returns>
    IDisposable? BeginReadPass() => null;

    /// <summary>
    /// Opens a seekable input stream for a storage path.
    /// </summary>
    /// <param name="path">
    /// Absolute path to read.
    /// </param>
    /// <returns>
    /// A seekable stream owned by the caller.
    /// </returns>
    FileStream OpenRead(string path);

    /// <summary>
    /// Opens a seekable writable stream. Truncation creates an empty file, otherwise the file must exist.
    /// </summary>
    /// <param name="path">
    /// Absolute path to write.
    /// </param>
    /// <param name="truncate">
    /// Whether to create or truncate the file.
    /// </param>
    /// <returns>
    /// A seekable writable stream owned by the caller.
    /// </returns>
    FileStream OpenWrite(string path, bool truncate = true);

    /// <summary>
    /// Creates a file that is not there yet and opens it for writing. The caller owns the file only when this succeeds.
    /// </summary>
    /// <param name="path">
    /// Absolute path of the new file; when anything exists there an <see cref="IOException"/> is thrown and it is left alone.
    /// </param>
    /// <returns>
    /// A seekable writable stream owned by the caller.
    /// </returns>
    FileStream OpenNew(string path);

    /// <summary>
    /// Lists immediate children with the size and modification time supplied by the file system.
    /// </summary>
    /// <param name="folder">
    /// Directory to list.
    /// </param>
    /// <returns>
    /// The immediate children of the directory.
    /// </returns>
    IReadOnlyList<StorageEntry> List(string folder);

    /// <summary>
    /// Checks whether the path identifies an existing directory.
    /// </summary>
    /// <param name="path">
    /// Absolute path to check.
    /// </param>
    /// <returns>
    /// True if the directory exists.
    /// </returns>
    bool DirectoryExists(string path);

    /// <summary>
    /// Whether a file exists.
    /// </summary>
    /// <param name="path">
    /// Absolute path.
    /// </param>
    /// <returns>
    /// <see langword="true"/> when the file exists.
    /// </returns>
    bool FileExists(string path);

    /// <summary>
    /// Size and modification time of a file.
    /// </summary>
    /// <param name="path">
    /// Absolute path.
    /// </param>
    /// <returns>
    /// The stamp, or <see langword="null"/> when the file does not exist.
    /// </returns>
    FileStamp? GetStamp(string path);

    /// <summary>
    /// Free bytes on the volume that holds the path (the nearest existing folder is used).
    /// </summary>
    /// <param name="path">
    /// Absolute path of a file or folder.
    /// </param>
    /// <returns>
    /// Free bytes.
    /// </returns>
    long GetFreeSpace(string path);

    /// <summary>
    /// Gets the size of the volume that holds a path.
    /// </summary>
    /// <param name="path">
    /// Absolute path of a file or folder.
    /// </param>
    /// <returns>
    /// The size in bytes, or 0 when it is unknown.
    /// </returns>
    long GetTotalSpace(string path) => 0;

    /// <summary>
    /// Creates a folder with its parents.
    /// </summary>
    /// <param name="path">
    /// Absolute path of the folder.
    /// </param>
    void CreateDirectory(string path);

    /// <summary>
    /// SHA-256 of the file content read from the beginning.
    /// </summary>
    /// <param name="path">
    /// Absolute path.
    /// </param>
    /// <returns>
    /// The hash, lower-case hex.
    /// </returns>
    string ComputeSha256(string path);

    /// <summary>
    /// Copies a file into a new file and flushes it to the disk (<c>fsync</c>).
    /// </summary>
    /// <param name="source">
    /// Absolute path of the source.
    /// </param>
    /// <param name="destination">
    /// Absolute path of the new file; an existing one is left alone and an <see cref="IOException"/> is thrown.
    /// </param>
    /// <param name="onChunk">
    /// Called after every written chunk (before the final flush) with the number of bytes written so far.
    /// </param>
    /// <param name="cancellationToken">
    /// Stops the copy.
    /// </param>
    void Copy(string source, string destination, Action<long>? onChunk, CancellationToken cancellationToken);

    /// <summary>
    /// Copies a file into a file that is not there yet (<see cref="OpenNew"/>) and flushes it to the disk. A copy that could not be finished is removed
    /// when it is known to be the one this call created, by the identity recorded before anything was written into it; otherwise it stays.
    /// </summary>
    /// <param name="source">
    /// Absolute path of the source.
    /// </param>
    /// <param name="destination">
    /// Absolute path of the new file; an existing one is left alone and an <see cref="IOException"/> is thrown.
    /// </param>
    /// <param name="created">
    /// Called once the new file exists and belongs to the caller.
    /// </param>
    /// <param name="cancellationToken">
    /// Stops the copy.
    /// </param>
    void CopyNew(string source, string destination, Action created, CancellationToken cancellationToken);

    /// <summary>
    /// Renames a file without overwriting.
    /// </summary>
    /// <param name="from">
    /// Absolute path of the file.
    /// </param>
    /// <param name="to">
    /// Absolute path of the new name; when a file exists there an <see cref="IOException"/> is thrown.
    /// </param>
    void Move(string from, string to);

    /// <summary>
    /// Publishes a verified replacement. The host provides atomic replacement or a recoverable journal.
    /// </summary>
    /// <param name="from">
    /// Absolute path of the file.
    /// </param>
    /// <param name="to">
    /// Absolute path of the file that is replaced (or created when it is not there).
    /// </param>
    void Replace(string from, string to);

    /// <summary>
    /// Replaces a file after checking both documents once more: the copy has to be the one the caller verified, and the target still the file it was
    /// made from. Anything else throws an <see cref="IOException"/> and leaves both where they are.
    /// </summary>
    /// <param name="from">
    /// Absolute path of the finished copy.
    /// </param>
    /// <param name="to">
    /// Absolute path of the file that is replaced.
    /// </param>
    /// <param name="verifiedHash">
    /// The SHA-256 of the finished copy.
    /// </param>
    /// <param name="originalHash">
    /// The SHA-256 of the file that is replaced; empty when nothing may be at the target.
    /// </param>
    /// <param name="exclusively">
    /// Runs the short destructive step after the checks while nobody may open the target, and returns <see langword="false"/> without running it when
    /// somebody holds the file; the replacement ends with a <see cref="FileHeldException"/> then.
    /// </param>
    void Replace(string from, string to, string verifiedHash, string originalHash, Func<Action, bool>? exclusively = null);

    /// <summary>
    /// Deletes a file; a missing file is not an error.
    /// </summary>
    /// <param name="path">
    /// Absolute path.
    /// </param>
    void Delete(string path);

    /// <summary>
    /// Deletes a folder when it is empty; anything else is left alone.
    /// </summary>
    /// <param name="path">
    /// Absolute path of the folder.
    /// </param>
    void DeleteDirectoryIfEmpty(string path);

    /// <summary>
    /// Lists the files under a folder, subfolders included. Links are neither listed nor followed.
    /// </summary>
    /// <param name="folder">
    /// Absolute path of the folder.
    /// </param>
    /// <returns>
    /// Absolute paths; empty when the folder does not exist.
    /// </returns>
    IEnumerable<string> EnumerateFiles(string folder);
}

/// <summary>
/// The player holds the file an operation has to remove: nothing was changed, and the operation is tried again later.
/// </summary>
public sealed class FileHeldException() : IOException("The file is held by the player.");

public static class StorageReads
{
    public static byte[] ReadBytes(this IPublishFileSystem files, string path)
    {
        using var stream = files.OpenRead(path);
        var bytes = new byte[checked((int)stream.Length)];
        stream.ReadExactly(bytes);
        return bytes;
    }

    /// <summary>
    /// Checks both documents of a replacement by their contents, the copy last: the original is given up only for a copy that was read right before.
    /// </summary>
    /// <param name="files">
    /// File operations.
    /// </param>
    /// <param name="from">
    /// Absolute path of the finished copy.
    /// </param>
    /// <param name="to">
    /// Absolute path of the file to replace.
    /// </param>
    /// <param name="verifiedHash">
    /// The SHA-256 the copy has to have.
    /// </param>
    /// <param name="originalHash">
    /// The SHA-256 the target has to have; empty when nothing may be there.
    /// </param>
    /// <returns>
    /// The stamps of both as the check saw them, for a last look right before the target is removed.
    /// </returns>
    internal static ReplacementStamps CheckReplacement(this IPublishFileSystem files, string from, string to, string verifiedHash, string originalHash)
    {
        var stamp = files.GetStamp(to);
        if (stamp is null ? originalHash.Length > 0 : originalHash.Length == 0 || files.ComputeSha256(to) != originalHash || files.GetStamp(to) != stamp)
        {
            throw new IOException("The file to replace is not the one the copy was made from.");
        }

        return new ReplacementStamps(stamp, files.CheckCopy(from, verifiedHash));
    }

    /// <summary>
    /// Reads the finished copy of a replacement once more.
    /// </summary>
    /// <param name="files">
    /// File operations.
    /// </param>
    /// <param name="copy">
    /// Absolute path of the copy.
    /// </param>
    /// <param name="verifiedHash">
    /// The SHA-256 it has to have; another one, or a missing copy, throws an <see cref="IOException"/>.
    /// </param>
    /// <returns>
    /// The stamp of the copy.
    /// </returns>
    internal static FileStamp CheckCopy(this IPublishFileSystem files, string copy, string verifiedHash)
    {
        var stamp = files.GetStamp(copy) ?? throw new FileNotFoundException("The verified replacement is missing.", copy);
        if (files.ComputeSha256(copy) != verifiedHash || files.GetStamp(copy) != stamp)
        {
            throw new IOException("The replacement differs from the copy that was verified.");
        }

        return stamp;
    }

    /// <summary>
    /// Runs the destructive step of a replacement when both documents are still what the check saw.
    /// </summary>
    /// <param name="files">
    /// File operations.
    /// </param>
    /// <param name="copy">
    /// Absolute path of the finished copy.
    /// </param>
    /// <param name="target">
    /// Absolute path of the file that is replaced.
    /// </param>
    /// <param name="seen">
    /// The stamps the check returned.
    /// </param>
    /// <param name="exclusively">
    /// Runs the step while nobody may open the target, or <see langword="null"/> when nobody can.
    /// </param>
    /// <param name="step">
    /// The step.
    /// </param>
    internal static void ReplaceUnchanged(this IPublishFileSystem files, string copy, string target, ReplacementStamps seen, Func<Action, bool>? exclusively,
        Action step)
    {
        void Guarded()
        {
            if (files.GetStamp(target) != seen.Target || files.GetStamp(copy) != seen.Copy)
            {
                throw new IOException("The file to replace or its copy changed during the replacement.");
            }

            step();
        }

        if (exclusively is null)
        {
            Guarded();
        }
        else if (!exclusively(Guarded))
        {
            throw new FileHeldException();
        }
    }

    /// <summary>
    /// Replaces a file without writing over anything: the file steps aside under a hidden name, the copy takes its place, and the file goes only after
    /// both were read where they stand. When either is not the one that was checked, everything goes back.
    /// </summary>
    /// <param name="files">
    /// The file system.
    /// </param>
    /// <param name="copy">
    /// The finished copy.
    /// </param>
    /// <param name="target">
    /// The file it replaces.
    /// </param>
    /// <param name="copyHash">
    /// SHA-256 of the copy.
    /// </param>
    /// <param name="originalHash">
    /// SHA-256 of the file, or an empty string when there is none.
    /// </param>
    /// <param name="exclusively">
    /// Runs the step while nobody may open the target, or <see langword="null"/> when nobody can.
    /// </param>
    internal static void Exchange(this IPublishFileSystem files, string copy, string target, string copyHash, string originalHash, Func<Action, bool>? exclusively)
    {
        var seen = files.CheckReplacement(copy, target, copyHash, originalHash);
        var aside = originalHash.Length == 0 ? null : HiddenName.Beside(target, ".pocketmusic.backup");
        files.ReplaceUnchanged(copy, target, seen, exclusively, () =>
        {
            if (aside is not null)
            {
                files.Move(target, aside);
            }

            try
            {
                files.Move(copy, target);
            }
            catch (Exception exception) when (aside is not null && exception is IOException or UnauthorizedAccessException)
            {
                PutBack(files, aside!, target);
                throw;
            }
        });

        if (files.ComputeSha256(target) == copyHash && (aside is null || files.ComputeSha256(aside) == originalHash))
        {
            if (aside is not null)
            {
                files.Delete(aside);
            }

            return;
        }

        if (files.ComputeSha256(target) == copyHash)
        {
            files.Move(target, copy);
        }

        if (aside is not null)
        {
            PutBack(files, aside, target);
        }

        throw new IOException("The replacement or its original is not the file that was verified.");
    }

    /// <summary>
    /// Gives a file that stepped aside its place again, or a free name beside it when another file came there.
    /// </summary>
    /// <param name="files">
    /// The file system.
    /// </param>
    /// <param name="aside">
    /// Where the file waits.
    /// </param>
    /// <param name="place">
    /// Where it was.
    /// </param>
    /// <returns>
    /// Where it is now.
    /// </returns>
    internal static string PutBack(this IPublishFileSystem files, string aside, string place)
    {
        var free = files.FileExists(place) ? Library.Layout.LibraryLayout.NextFreePath(place, files.FileExists) : place;
        files.Move(aside, free);
        return free;
    }
}

/// <summary>
/// What a check of a replacement saw.
/// </summary>
/// <param name="Target">
/// The file that is replaced, or <see langword="null"/> when there was none.
/// </param>
/// <param name="Copy">
/// The finished copy.
/// </param>
internal readonly record struct ReplacementStamps(FileStamp? Target, FileStamp Copy);

/// <summary>
/// Plain .NET implementation of <see cref="IPublishFileSystem"/> (<c>FileStream.Flush(true)</c>, <c>File.Move</c>).
/// </summary>
public class LocalFileSystem : IPublishFileSystem
{
    private const int BufferSize = 1024 * 1024;

    // Hidden files too, as every listing without options has them; a link leads to what is not in the folder.
    private static readonly EnumerationOptions OwnFiles = new()
    {
        RecurseSubdirectories = true,
        IgnoreInaccessible = false,
        AttributesToSkip = FileAttributes.ReparsePoint,
    };

    public virtual void RecoverRename() { }

    public virtual IDisposable? BeginReadPass() => null;

    public virtual FileStream OpenRead(string path) =>
        new(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);

    public virtual FileStream OpenWrite(string path, bool truncate = true) =>
        new(path, truncate ? FileMode.Create : FileMode.Open, FileAccess.ReadWrite, FileShare.None);

    /// <inheritdoc />
    public virtual FileStream OpenNew(string path) => new(path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None);

    public virtual bool DirectoryExists(string path) => Directory.Exists(path);

    public virtual IReadOnlyList<StorageEntry> List(string folder) =>
        new DirectoryInfo(folder).EnumerateFileSystemInfos()
            .Where(item => item.LinkTarget is null)
            .Select(item => new StorageEntry(item.FullName, item is DirectoryInfo,
                new FileStamp(item is FileInfo file ? file.Length : 0, new DateTimeOffset(item.LastWriteTimeUtc).ToUnixTimeMilliseconds())))
            .ToList();

    /// <inheritdoc />
    public virtual bool FileExists(string path)
    {
        return File.Exists(path);
    }

    /// <inheritdoc />
    public virtual FileStamp? GetStamp(string path)
    {
        if (path.Contains('\0'))
        {
            // The row of a file that is nowhere has a path no storage can have.
            return null;
        }

        var info = new FileInfo(path);
        return info.Exists
            ? new FileStamp(info.Length, new DateTimeOffset(info.LastWriteTimeUtc).ToUnixTimeMilliseconds())
            : null;
    }

    /// <inheritdoc />
    public virtual long GetFreeSpace(string path) => VolumeFor(path)?.AvailableFreeSpace ?? long.MaxValue;

    /// <inheritdoc />
    public virtual long GetTotalSpace(string path) => VolumeFor(path)?.TotalSize ?? 0;

    private static DriveInfo? VolumeFor(string path)
    {
        var current = Path.GetFullPath(path);
        while (!string.IsNullOrEmpty(current) && !Directory.Exists(current))
            current = Path.GetDirectoryName(current);

        return string.IsNullOrEmpty(current) ? null : new DriveInfo(current);
    }

    /// <inheritdoc />
    public virtual void CreateDirectory(string path)
    {
        Directory.CreateDirectory(path);
    }

    /// <inheritdoc />
    public string ComputeSha256(string path)
    {
        using var stream = OpenRead(path);
        return Convert.ToHexStringLower(SHA256.HashData(stream));
    }

    /// <inheritdoc />
    public virtual void Copy(string source, string destination, Action<long>? onChunk, CancellationToken cancellationToken)
    {
        using var input = OpenRead(source);
        using var output = OpenNew(destination);
        Pump(input, output, onChunk, cancellationToken);
    }

    /// <inheritdoc />
    public virtual void CopyNew(string source, string destination, Action created, CancellationToken cancellationToken)
    {
        using var input = OpenRead(source);
        using var output = OpenNew(destination);

        // Which file this is, before the first byte goes into it: at the end the name may belong to another one.
        var own = PlaceOf(output);
        try
        {
            created();
            Pump(input, output, null, cancellationToken);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or OperationCanceledException)
        {
            if (own is not null && PlaceOf(output) == own)
            {
                Delete(destination);
            }

            throw;
        }
    }

    // Where the system keeps the open file itself: another place, or a mark of deletion, when the name was taken from it. Null when the system does not tell.
    private protected static string? PlaceOf(FileStream file)
    {
        try
        {
            return File.ResolveLinkTarget($"/proc/self/fd/{file.SafeFileHandle.DangerousGetHandle()}", returnFinalTarget: false)?.FullName;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>
    /// Copies the rest of a stream and flushes it to the disk.
    /// </summary>
    /// <param name="input">
    /// The source.
    /// </param>
    /// <param name="output">
    /// The destination.
    /// </param>
    /// <param name="onChunk">
    /// Told how many bytes are written.
    /// </param>
    /// <param name="cancellationToken">
    /// Stops the copy between chunks.
    /// </param>
    protected static void Pump(FileStream input, FileStream output, Action<long>? onChunk, CancellationToken cancellationToken)
    {
        var buffer = new byte[BufferSize];
        long written = 0;
        int read;
        while ((read = input.Read(buffer, 0, buffer.Length)) > 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            output.Write(buffer, 0, read);
            written += read;
            onChunk?.Invoke(written);
        }

        output.Flush(flushToDisk: true);
    }

    /// <inheritdoc />
    public virtual void Move(string from, string to)
    {
        AtomicRename.Move(from, to);
    }

    /// <inheritdoc />
    public virtual void Replace(string from, string to, string verifiedHash, string originalHash, Func<Action, bool>? exclusively = null)
    {
        this.Exchange(from, to, verifiedHash, originalHash, exclusively);
    }

    /// <inheritdoc />
    public virtual void Replace(string from, string to)
    {
        File.Move(from, to, overwrite: true);
    }

    /// <inheritdoc />
    public virtual void Delete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (DirectoryNotFoundException)
        {
            // No folder, no file: the same as a missing file.
        }
    }

    /// <inheritdoc />
    public virtual void DeleteDirectoryIfEmpty(string path)
    {
        if (Directory.Exists(path) && !Directory.EnumerateFileSystemEntries(path).Any())
        {
            Directory.Delete(path);
        }
    }

    /// <inheritdoc />
    public virtual IEnumerable<string> EnumerateFiles(string folder)
    {
        return Directory.Exists(folder)
            ? Directory.EnumerateFiles(folder, "*", OwnFiles)
            : [];
    }
}
