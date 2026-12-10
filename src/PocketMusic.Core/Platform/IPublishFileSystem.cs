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
/// File operations of the publication protocol; the fakes of the tests inject failures at chosen steps.
/// </summary>
public interface IPublishFileSystem
{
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
    /// Renames a file over an existing one in a single step, so that the target path is never empty.
    /// </summary>
    /// <param name="from">
    /// Absolute path of the file.
    /// </param>
    /// <param name="to">
    /// Absolute path of the file that is replaced (or created when it is not there).
    /// </param>
    void Replace(string from, string to);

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

/// <summary>
/// Plain .NET implementation of <see cref="IPublishFileSystem"/> (<c>FileStream.Flush(true)</c>, <c>File.Move</c>).
/// </summary>
public class LocalFileSystem : IPublishFileSystem
{
    private const int BufferSize = 1024 * 1024;

    /// <inheritdoc />
    public bool FileExists(string path)
    {
        return File.Exists(path);
    }

    /// <inheritdoc />
    public FileStamp? GetStamp(string path)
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
    public void CreateDirectory(string path)
    {
        Directory.CreateDirectory(path);
    }

    /// <inheritdoc />
    public string ComputeSha256(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, BufferSize);
        return Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(stream));
    }

    /// <inheritdoc />
    public virtual void Copy(string source, string destination, Action<long>? onChunk, CancellationToken cancellationToken)
    {
        using var input = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, BufferSize);
        using var output = new FileStream(destination, FileMode.Create, FileAccess.Write, FileShare.None, BufferSize);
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
    public virtual void Replace(string from, string to)
    {
        File.Move(from, to, overwrite: true);
    }

    /// <inheritdoc />
    public void Delete(string path)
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
    public void DeleteDirectoryIfEmpty(string path)
    {
        if (Directory.Exists(path) && !Directory.EnumerateFileSystemEntries(path).Any())
        {
            Directory.Delete(path);
        }
    }

    /// <inheritdoc />
    public IEnumerable<string> EnumerateFiles(string folder)
    {
        return Directory.Exists(folder)
            ? Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories)
            : [];
    }
}
