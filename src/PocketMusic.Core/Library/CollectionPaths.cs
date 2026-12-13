namespace PocketMusic.Core.Library;

/// <summary>
/// Folders of the collection under <c>Music/PocketMusic</c>.
/// </summary>
public static class CollectionPaths
{
    /// <summary>
    /// Name of the folder with the collection's files.
    /// </summary>
    public const string LibraryFolder = "Library";

    /// <summary>
    /// Name of the folder with incoming files waiting for import.
    /// </summary>
    public const string InboxFolder = "Inbox";

    /// <summary>
    /// Name of the folder with backups; never scanned.
    /// </summary>
    public const string BackupFolder = ".backup";

    /// <summary>
    /// Absolute path of <c>Library/</c>.
    /// </summary>
    /// <param name="collectionRoot">
    /// Absolute path of <c>Music/PocketMusic</c>.
    /// </param>
    /// <returns>
    /// The path of <c>Library/</c>.
    /// </returns>
    public static string Library(string collectionRoot)
    {
        return Path.Combine(collectionRoot, LibraryFolder);
    }

    /// <summary>
    /// Absolute path of <c>Inbox/</c>.
    /// </summary>
    /// <param name="collectionRoot">
    /// Absolute path of <c>Music/PocketMusic</c>.
    /// </param>
    /// <returns>
    /// The path of <c>Inbox/</c>.
    /// </returns>
    public static string Inbox(string collectionRoot)
    {
        return Path.Combine(collectionRoot, InboxFolder);
    }

    /// <summary>
    /// Whether <paramref name="path"/> is <paramref name="folder"/> itself or lies inside it.
    /// </summary>
    /// <param name="path">
    /// Absolute path to check.
    /// </param>
    /// <param name="folder">
    /// Absolute path of the folder.
    /// </param>
    /// <returns>
    /// <see langword="true"/> when the path is inside the folder.
    /// </returns>
    public static bool IsInside(string path, string folder)
    {
        var trimmed = folder.TrimEnd(Path.DirectorySeparatorChar);
        return path.Equals(trimmed, StringComparison.Ordinal)
            || path.StartsWith(trimmed + Path.DirectorySeparatorChar, StringComparison.Ordinal);
    }

    /// <summary>
    /// Whether <paramref name="path"/> may hold a library entry: canonical, strictly inside <paramref name="libraryRoot"/>,
    /// with no component that starts with <c>.</c> and no folder on the way that is a link.
    /// </summary>
    /// <param name="path">
    /// Absolute path of a file or folder.
    /// </param>
    /// <param name="libraryRoot">
    /// Absolute path of <c>Library/</c>.
    /// </param>
    /// <param name="checkLinks">
    /// Whether to look at the file system for folder links (scan entry points do; pure path checks do not).
    /// </param>
    /// <returns>
    /// <see langword="true"/> when the path is a plain path inside <c>Library/</c>.
    /// </returns>
    public static bool IsInLibrary(string path, string libraryRoot, bool checkLinks)
    {
        var root = Path.GetFullPath(libraryRoot).TrimEnd(Path.DirectorySeparatorChar);
        if (!Path.IsPathFullyQualified(path) || !string.Equals(Path.GetFullPath(path), path.TrimEnd(Path.DirectorySeparatorChar), StringComparison.Ordinal))
        {
            return false;
        }

        if (!IsInside(path, root))
        {
            return false;
        }

        var relative = Path.GetRelativePath(root, path);
        if (relative == ".")
        {
            return true;
        }

        var current = root;
        foreach (var part in relative.Split(Path.DirectorySeparatorChar))
        {
            if (part.StartsWith('.'))
            {
                return false;
            }

            current = Path.Combine(current, part);
            if (checkLinks && Directory.Exists(current) && new DirectoryInfo(current).LinkTarget is not null)
            {
                return false;
            }
        }

        return true;
    }
}
