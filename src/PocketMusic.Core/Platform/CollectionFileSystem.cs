using PocketMusic.Core.Library;

namespace PocketMusic.Core.Platform;

/// <summary>
/// The file operations on the collection. Whatever deletes, creates or writes in it is refused when the file or a folder above it, up to the folder of
/// the collection or of the music, is a symbolic link: it would change something the collection does not hold. Reading goes on, and so does everything
/// outside these folders; the folders themselves may lie behind links, as the shared storage of a phone does.
/// </summary>
internal sealed class CollectionFileSystem : IPublishFileSystem
{
    private readonly IPublishFileSystem _files;
    private readonly Func<string[]> _roots;

    private CollectionFileSystem(IPublishFileSystem files, Func<string[]> roots)
    {
        _files = files;
        _roots = roots;
    }

    /// <summary>
    /// Guards the folders of the collection and of the music.
    /// </summary>
    /// <param name="files">
    /// The file system of the host.
    /// </param>
    /// <param name="storage">
    /// Where the folders are now.
    /// </param>
    /// <returns>
    /// The guarded file system.
    /// </returns>
    public static IPublishFileSystem Of(IPublishFileSystem files, IStorageAccess storage) =>
        files as CollectionFileSystem ?? new CollectionFileSystem(files, () => [storage.LibraryRoot, storage.CollectionRoot]);

    /// <summary>
    /// Guards one folder.
    /// </summary>
    /// <param name="files">
    /// The file system of the host.
    /// </param>
    /// <param name="root">
    /// The folder.
    /// </param>
    /// <returns>
    /// The guarded file system.
    /// </returns>
    public static IPublishFileSystem Of(IPublishFileSystem files, string root) =>
        files as CollectionFileSystem ?? new CollectionFileSystem(files, () => [root]);

    /// <summary>
    /// Whether a path leads through a symbolic link below the folder it is in.
    /// </summary>
    /// <param name="path">
    /// Absolute path.
    /// </param>
    /// <param name="root">
    /// The folder; what is above it is not looked at.
    /// </param>
    /// <returns>
    /// <see langword="true"/> when the path is in the folder, and it or a folder on the way to it is a link.
    /// </returns>
    public static bool IsBehindLink(string path, string root)
    {
        if (path.Contains('\0'))
        {
            return false;
        }

        var top = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar);
        var full = Path.GetFullPath(path);
        if (!CollectionPaths.IsInside(full, top))
        {
            return false;
        }

        for (var current = full; current is not null && current.Length > top.Length; current = Path.GetDirectoryName(current))
        {
            FileSystemInfo entry = Directory.Exists(current) ? new DirectoryInfo(current) : new FileInfo(current);
            if (entry.LinkTarget is not null)
            {
                return true;
            }
        }

        return false;
    }

    public void RecoverRename() => _files.RecoverRename();

    public IDisposable? BeginReadPass() => _files.BeginReadPass();

    public FileStream OpenRead(string path) => _files.OpenRead(path);

    public FileStream OpenWrite(string path, bool truncate = true) => _files.OpenWrite(Own(path), truncate);

    public FileStream OpenNew(string path) => _files.OpenNew(Own(path));

    public IReadOnlyList<StorageEntry> List(string folder) => _files.List(folder);

    public bool DirectoryExists(string path) => _files.DirectoryExists(path);

    public bool FileExists(string path) => _files.FileExists(path);

    public FileStamp? GetStamp(string path) => _files.GetStamp(path);

    public long GetFreeSpace(string path) => _files.GetFreeSpace(path);

    public long GetTotalSpace(string path) => _files.GetTotalSpace(path);

    public void CreateDirectory(string path) => _files.CreateDirectory(Own(path));

    public string ComputeSha256(string path) => _files.ComputeSha256(path);

    public void Copy(string source, string destination, Action<long>? onChunk, CancellationToken cancellationToken) =>
        _files.Copy(source, Own(destination), onChunk, cancellationToken);

    public void CopyNew(string source, string destination, Action created, CancellationToken cancellationToken) =>
        _files.CopyNew(source, Own(destination), created, cancellationToken);

    public void Move(string from, string to) => _files.Move(Own(from), Own(to));

    public void Replace(string from, string to) => _files.Replace(Own(from), Own(to));

    public void Replace(string from, string to, string verifiedHash, string originalHash, Func<Action, bool>? exclusively = null) =>
        _files.Replace(Own(from), Own(to), verifiedHash, originalHash, exclusively);

    public void Delete(string path) => _files.Delete(Own(path));

    public void DeleteDirectoryIfEmpty(string path) => _files.DeleteDirectoryIfEmpty(Own(path));

    public IEnumerable<string> EnumerateFiles(string folder) => _files.EnumerateFiles(folder);

    private string Own(string path)
    {
        // The nearest folder counts: the folder of the music may itself be a link in the one of the collection.
        var root = path.Contains('\0') ? null : _roots().FirstOrDefault(root => CollectionPaths.IsInside(Path.GetFullPath(path), Path.GetFullPath(root)));
        return root is null || !IsBehindLink(path, root)
            ? path
            : throw new IOException("The path leads through a link out of the collection: " + path);
    }
}
