namespace PocketMusic.Core.Library.Scanning;

/// <summary>
/// What a scan covers: the whole <c>Library/</c> or some of its folders (each with its subfolders).
/// </summary>
public sealed class ScanScope
{
    private ScanScope(IReadOnlySet<string>? folders)
    {
        Folders = folders;
    }

    /// <summary>
    /// The whole <c>Library/</c>.
    /// </summary>
    public static ScanScope Full { get; } = new(null);

    /// <summary>
    /// Folders to scan; <see langword="null"/> for the whole <c>Library/</c>.
    /// </summary>
    public IReadOnlySet<string>? Folders { get; }

    /// <summary>
    /// Whether the scope is the whole <c>Library/</c>.
    /// </summary>
    public bool IsFull => Folders is null;

    /// <summary>
    /// A scope of some folders.
    /// </summary>
    /// <param name="folders">
    /// Absolute paths of the folders.
    /// </param>
    /// <returns>
    /// The scope.
    /// </returns>
    public static ScanScope ForFolders(IEnumerable<string> folders)
    {
        var set = new HashSet<string>(folders.Select(f => f.TrimEnd(Path.DirectorySeparatorChar)), StringComparer.Ordinal);
        return new ScanScope(set);
    }

    /// <summary>
    /// The smallest scope that covers both.
    /// </summary>
    /// <param name="other">
    /// Another scope.
    /// </param>
    /// <returns>
    /// The union.
    /// </returns>
    public ScanScope Merge(ScanScope other)
    {
        if (IsFull || other.IsFull)
        {
            return Full;
        }

        return ForFolders(Folders!.Concat(other.Folders!));
    }

    /// <summary>
    /// The folders to walk under <paramref name="libraryRoot"/>, without folders inside other folders of the scope.
    /// </summary>
    /// <param name="libraryRoot">
    /// Absolute path of <c>Library/</c>.
    /// </param>
    /// <returns>
    /// The roots of the walk.
    /// </returns>
    public IReadOnlyList<string> Roots(string libraryRoot)
    {
        if (Folders is null)
        {
            return [libraryRoot];
        }

        // Only plain folders inside Library/: no dot folders, no "..", no links leading elsewhere.
        var inside = Folders.Where(f => CollectionPaths.IsInLibrary(f, libraryRoot, checkLinks: true)).OrderBy(f => f.Length).ToList();
        var roots = new List<string>();
        foreach (var folder in inside)
        {
            if (!roots.Any(r => CollectionPaths.IsInside(folder, r)))
            {
                roots.Add(folder);
            }
        }

        return roots;
    }
}
