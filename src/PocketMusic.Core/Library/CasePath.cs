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
