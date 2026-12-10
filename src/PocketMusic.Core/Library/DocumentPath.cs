namespace PocketMusic.Core.Library;

/// <summary>
/// Metadata returned by the document provider for a single child.
/// </summary>
public sealed record DocumentEntry(string Id, string Name, bool Directory, long Size, long Modified);

/// <summary>
/// Maps database paths to primary-volume document IDs. An instance caches directory IDs for one walk.
/// </summary>
public sealed class DocumentPath(string root, Func<string, DocumentEntry?> query, Func<string, IReadOnlyList<DocumentEntry>> list)
{
    /// <summary>
    /// Authority of the Android primary external storage provider.
    /// </summary>
    public const string Authority = "com.android.externalstorage.documents";
    /// <summary>
    /// Document ID of the collection tree.
    /// </summary>
    public const string RootId = "primary:Music/PocketMusic";
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, string> _directories = new(StringComparer.Ordinal);

    /// <summary>
    /// Checks the provider, volume and exact root of a returned tree URI.
    /// </summary>
    public static bool IsCollectionTree(string? uri) =>
        Uri.TryCreate(uri, UriKind.Absolute, out var value) && value.Scheme == "content" &&
        value.Authority == Authority && value.Query.Length == 0 && value.Fragment.Length == 0 &&
        value.AbsolutePath.Split('/') is ["", "tree", var id] && Uri.UnescapeDataString(id) == RootId;

    /// <summary>
    /// Checks whether a full path is inside the collection.
    /// </summary>
    public bool Contains(string path) => CollectionPaths.IsInside(Path.GetFullPath(path), root);

    /// <summary>
    /// Builds a direct primary-volume ID without querying the provider.
    /// </summary>
    public string DocumentId(string path) => DirectId(root, path);

    /// <summary>
    /// Encodes a collection path without allocating a directory cache or contacting the provider.
    /// </summary>
    public static string DirectId(string root, string path)
    {
        if (!CollectionPaths.IsInside(Path.GetFullPath(path), root)) throw new ArgumentOutOfRangeException(nameof(path));
        var relative = Path.GetRelativePath(root, path);
        return relative == "." ? RootId : RootId + "/" + relative;
    }

    /// <summary>
    /// Lists a directory and remembers the IDs of its children for the current pass.
    /// </summary>
    public IReadOnlyList<DocumentEntry> ListDirectory(string path)
    {
        if (!Contains(path)) throw new ArgumentOutOfRangeException(nameof(path));
        var id = _directories.TryGetValue(path, out var cached) ? cached : Resolve(path)?.Id;
        if (id is null) throw new DirectoryNotFoundException(path);
        var children = list(id);
        foreach (var child in children.Where(e => e.Directory && e.Name is not ("." or "..") && Path.GetFileName(e.Name) == e.Name))
            _directories[Path.Combine(path, child.Name)] = child.Id;
        return children;
    }

    /// <summary>
    /// Looks up a direct ID and walks the directory tree if the provider rejects the ID.
    /// </summary>
    public DocumentEntry? Resolve(string path)
    {
        var id = DocumentId(path);
        try { return query(id); }
        catch (DocumentIdRejectedException) when (id != RootId)
        {
            // The provider requires IDs returned by a directory listing.
        }
        return WalkTo(path);
    }

    /// <summary>
    /// Resolves a rejected direct ID by listing each component inside the collection.
    /// </summary>
    public DocumentEntry? WalkTo(string path)
    {
        if (!Contains(path)) throw new ArgumentOutOfRangeException(nameof(path));
        var relative = Path.GetRelativePath(root, path);
        var parent = RootId;
        var current = root;
        DocumentEntry? entry = null;
        foreach (var name in relative.Split(Path.DirectorySeparatorChar))
        {
            current = Path.Combine(current, name);
            if (current != path && _directories.TryGetValue(current, out var cached))
            {
                parent = cached;
                continue;
            }
            entry = list(parent).FirstOrDefault(d => d.Name == name);
            if (entry is null) return null;
            parent = entry.Id;
            if (entry.Directory) _directories[current] = parent;
        }
        return entry;
    }
}

/// <summary>
/// Signals that a provider requires opaque IDs for direct document queries.
/// </summary>
public sealed class DocumentIdRejectedException(Exception? cause = null) : IOException("The provider rejected the document ID.", cause);

/// <summary>
/// Verifies the displayed name after a provider rename.
/// </summary>
public static class DocumentRename
{
    /// <summary>
    /// Restores the temporary name when the provider chose a different destination.
    /// </summary>
    public static void Check(string requested, string actual, Func<bool> restoreTemporary)
    {
        if (actual == requested) return;
        if (!restoreTemporary()) throw new IOException("The provider could not restore the temporary document name.");
        throw new IOException("Another writer took the requested document name.");
    }
}

/// <summary>
/// The provider rewrote a requested filename for reasons other than a name collision.
/// </summary>
public sealed class DocumentNameRejectedException(string name) : IOException($"The provider cannot preserve the name '{name}'.");
