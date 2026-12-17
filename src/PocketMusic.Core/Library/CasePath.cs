using PocketMusic.Core.Platform;

namespace PocketMusic.Core.Library;

/// <summary>
/// Resolves path components using the spelling returned by the storage provider.
/// </summary>
internal sealed class CasePath(IPublishFileSystem files, string root)
{
    private readonly Dictionary<string, IReadOnlyList<StorageEntry>> _children = new(StringComparer.Ordinal);

    internal string DirectoryPath(string path) => Resolve(path, directory: true, allowMissing: true) ?? path;

    internal StorageEntry? ExistingFile(string path)
    {
        var actual = Resolve(path, directory: false, allowMissing: false);
        if (actual is null || Path.GetDirectoryName(actual) is not { } folder)
            return null;
        return Children(folder).FirstOrDefault(entry => entry.Path == actual && !entry.IsDirectory);
    }

    /// <summary>
    /// The listed file a path leads to: the one with this very name, else the only one whose name differs by the case or the form of its letters.
    /// </summary>
    /// <param name="path">
    /// Absolute path in the library.
    /// </param>
    /// <returns>
    /// The path as it is listed, or <see langword="null"/> when there is no such file or several could be meant.
    /// </returns>
    internal string? ListedFile(string path)
    {
        static string Key(string name) => name.Normalize(System.Text.NormalizationForm.FormC).ToUpperInvariant();
        if (path == root || !CollectionPaths.IsInLibrary(path, root, checkLinks: false))
            return null;

        var parts = Path.GetRelativePath(root, path).Split(Path.DirectorySeparatorChar);
        var parent = root;
        for (var i = 0; i < parts.Length; i++)
        {
            var listed = Children(parent).Where(entry => entry.IsDirectory == i < parts.Length - 1).Select(entry => entry.Path).ToList();
            var exact = listed.Find(entry => Path.GetFileName(entry) == parts[i]);
            if (exact is null && listed.Where(entry => Key(Path.GetFileName(entry)) == Key(parts[i])).Take(2).ToList() is [var only])
                exact = only;
            if (exact is null)
                return null;
            parent = exact;
        }
        return parent;
    }

    private string? Resolve(string path, bool directory, bool allowMissing)
    {
        if (!CollectionPaths.IsInLibrary(path, root, checkLinks: false))
            return null;
        if (path == root)
            return directory ? root : null;

        var parts = Path.GetRelativePath(root, path).Split(Path.DirectorySeparatorChar);
        var parent = root;
        for (var i = 0; i < parts.Length; i++)
        {
            var name = parts[i];
            var folders = directory || i < parts.Length - 1;
            var matches = Children(parent).Where(entry => entry.IsDirectory == folders &&
                string.Equals(Path.GetFileName(entry.Path), name, StringComparison.OrdinalIgnoreCase)).ToList();
            var match = matches.FirstOrDefault(entry => Path.GetFileName(entry.Path) == name);
            if (match is null && matches is [var unique])
                match = unique;
            if (match is null)
                return allowMissing ? Path.Combine(parent, Path.Combine(parts[i..])) : null;
            parent = match.Path;
        }
        return parent;
    }

    private IReadOnlyList<StorageEntry> Children(string path)
    {
        if (!_children.TryGetValue(path, out var children))
            _children[path] = children = files.DirectoryExists(path) ? files.List(path) : [];
        return children;
    }
}
