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
    /// Absolute path of the new file; an existing file is replaced.
    /// </param>
    /// <param name="onChunk">
    /// Called after every written chunk (before the final flush) with the number of bytes written so far.
    /// </param>
    /// <param name="cancellationToken">
    /// Stops the copy.
    /// </param>
    void Copy(string source, string destination, Action<long>? onChunk, CancellationToken cancellationToken);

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
    /// Replaces a file whose temporary and original contents have already been verified by the caller.
    /// </summary>
    void Replace(string from, string to, string verifiedHash, string originalHash) => Replace(from, to);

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
    /// Lists the files under a folder, subfolders included.
    /// </summary>
    /// <param name="folder">
    /// Absolute path of the folder.
    /// </param>
    /// <returns>
    /// Absolute paths; empty when the folder does not exist.
    /// </returns>
    IEnumerable<string> EnumerateFiles(string folder);
}

public static class StorageReads
{
    public static byte[] ReadBytes(this IPublishFileSystem files, string path)
    {
        using var stream = files.OpenRead(path);
        var bytes = new byte[checked((int)stream.Length)];
        stream.ReadExactly(bytes);
        return bytes;
    }
}

/// <summary>
/// Plain .NET implementation of <see cref="IPublishFileSystem"/> (<c>FileStream.Flush(true)</c>, <c>File.Move</c>).
/// </summary>
public class LocalFileSystem : IPublishFileSystem
{
    private const int BufferSize = 1024 * 1024;

    public virtual void RecoverRename() { }

    public virtual IDisposable? BeginReadPass() => null;

    public virtual FileStream OpenRead(string path) =>
        new(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);

    public virtual FileStream OpenWrite(string path, bool truncate = true) =>
        new(path, truncate ? FileMode.Create : FileMode.Open, FileAccess.ReadWrite, FileShare.None);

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
        var info = new FileInfo(path);
        return info.Exists
            ? new FileStamp(info.Length, new DateTimeOffset(info.LastWriteTimeUtc).ToUnixTimeMilliseconds())
            : null;
    }

    /// <inheritdoc />
    public virtual long GetFreeSpace(string path)
    {
        var current = Path.GetDirectoryName(Path.GetFullPath(path));
        while (!string.IsNullOrEmpty(current) && !Directory.Exists(current))
        {
            current = Path.GetDirectoryName(current);
        }

        return string.IsNullOrEmpty(current) ? long.MaxValue : new DriveInfo(current).AvailableFreeSpace;
    }

    /// <inheritdoc />
    public virtual long GetTotalSpace(string path)
    {
        var current = Path.GetFullPath(path);
        while (!string.IsNullOrEmpty(current) && !Directory.Exists(current))
        {
            current = Path.GetDirectoryName(current);
        }

        return string.IsNullOrEmpty(current) ? 0 : new DriveInfo(current).TotalSize;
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
        return Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(stream));
    }

    /// <inheritdoc />
    public virtual void Copy(string source, string destination, Action<long>? onChunk, CancellationToken cancellationToken)
    {
        using var input = OpenRead(source);
        using var output = OpenWrite(destination);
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
    public virtual void Replace(string from, string to, string verifiedHash, string originalHash) => Replace(from, to);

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
            ? Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories)
            : [];
    }
}
