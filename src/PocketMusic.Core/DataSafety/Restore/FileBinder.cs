using Microsoft.Data.Sqlite;
using PocketMusic.Core.Library;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Platform;

namespace PocketMusic.Core.DataSafety.Restore;

/// <summary>
/// Binds the file rows of a restored database to the files on this phone: by path and size first; for the rest, files of
/// <c>Library/</c> of the same size are hashed and compared with the stored hash, so a moved file keeps its track; what is
/// not found is marked missing (greyed in lists, the track and its history stay). Files the database does not know are left
/// for the scanner.
/// </summary>
public sealed class FileBinder
{
    private const string LibraryMarker = "/PocketMusic/Library/";

    private readonly IPublishFileSystem _files;

    /// <summary>
    /// Creates the binder.
    /// </summary>
    /// <param name="files">
    /// File system.
    /// </param>
    public FileBinder(IPublishFileSystem files)
    {
        _files = files;
    }

    /// <summary>
    /// Binds the rows.
    /// </summary>
    /// <param name="database">
    /// Open connection to the restored database.
    /// </param>
    /// <param name="libraryRoot">
    /// Absolute path of <c>Library/</c> on this phone.
    /// </param>
    /// <param name="now">
    /// Unix milliseconds for <c>missing_since</c>.
    /// </param>
    /// <param name="cancellationToken">
    /// Stops the work between files.
    /// </param>
    /// <returns>
    /// How many rows were kept, moved and marked missing.
    /// </returns>
    public BindResult Bind(SqliteConnection database, string libraryRoot, long now, CancellationToken cancellationToken)
    {
        var rows = database.Query("SELECT id, path, size, sha256 FROM file", r => (Id: r.GetInt64(0), Path: r.GetString(1), Size: r.GetInt64(2), Sha: r.GetStringOrNull(3)));

        // Only paths that are confirmed on this phone are reserved. A path that was only the old home of a row that did not
        // survive stays free for a file that moved into it.
        var claimed = new HashSet<string>(StringComparer.Ordinal);
        var assignments = new Dictionary<long, string>();
        var unresolved = new List<(long Id, string Path, long Size, string? Sha)>();
        var kept = 0;
        foreach (var row in rows)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (IsPlainLibraryFile(row.Path, row.Size, libraryRoot) && claimed.Add(row.Path))
            {
                kept++;
            }
            else
            {
                unresolved.Add(row);
            }
        }

        var stillUnresolved = new List<(long Id, string Path, long Size, string? Sha)>();
        foreach (var row in unresolved)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var rebased = Rebase(row.Path, libraryRoot);
            if (rebased is not null && !claimed.Contains(rebased) && IsPlainLibraryFile(rebased, row.Size, libraryRoot))
            {
                claimed.Add(rebased);
                assignments[row.Id] = rebased;
            }
            else
            {
                stillUnresolved.Add(row);
            }
        }

        var missingRows = new List<(long Id, string Path)>();
        var elsewhere = new List<long>();
        if (stillUnresolved.Count > 0)
        {
            var bySize = IndexBySize(libraryRoot, claimed);
            var hashes = new Dictionary<string, (FileStamp Stamp, string Hash)>(StringComparer.Ordinal);
            foreach (var row in stillUnresolved)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var found = row.Sha is null || !bySize.TryGetValue(row.Size, out var candidates)
                    ? null
                    : candidates.FirstOrDefault(c => !claimed.Contains(c) && HashOf(c, hashes) == row.Sha);
                if (found is not null)
                {
                    claimed.Add(found);
                    assignments[row.Id] = found;
                    elsewhere.Add(row.Id);
                }
                else
                {
                    missingRows.Add((row.Id, row.Path));
                }
            }
        }

        using var transaction = database.BeginTransaction();

        // Paths are unique in the table: rows that move first leave their old paths, so no row waits for another one.
        foreach (var id in assignments.Keys)
        {
            database.Execute("UPDATE file SET path = @path WHERE id = @id", ("@path", "\0moving:" + id.ToString(System.Globalization.CultureInfo.InvariantCulture)), ("@id", id));
        }

        // A missing file can also occupy a destination. Its placeholder must not claim another file's path.
        var reserved = rows.Select(row => row.Path).ToHashSet(StringComparer.Ordinal);
        reserved.UnionWith(claimed);
        foreach (var (id, path) in missingRows)
        {
            var placeholder = path;
            if (claimed.Contains(path))
            {
                placeholder += ".missing-" + id.ToString(System.Globalization.CultureInfo.InvariantCulture);
                while (!reserved.Add(placeholder)) placeholder += ".missing";
            }

            database.Execute("UPDATE file SET publish_state = 'missing', missing_since = @now, path = @path WHERE id = @id",
                ("@now", now), ("@path", placeholder), ("@id", id));
        }

        foreach (var (id, path) in assignments)
        {
            database.Execute("UPDATE file SET path = @path WHERE id = @id", ("@path", path), ("@id", id));
        }

        // Nobody sent the file at this other place to the trash. As after a scan that finds it there, its track is back in the library.
        foreach (var id in elsewhere)
        {
            database.Execute(
                "UPDATE track SET state = 'active', trashed_at = NULL WHERE state = 'trashed' AND id IN (SELECT track_id FROM track_file WHERE file_id = @id)", ("@id", id));
        }

        transaction.Commit();
        return new BindResult(kept, assignments.Count, missingRows.Count);
    }

    private bool IsPlainLibraryFile(string path, long size, string libraryRoot)
    {
        return CollectionPaths.IsInLibrary(path, libraryRoot, checkLinks: true)
            && StampOf(path) is { } stamp
            && stamp.Size == size;
    }

    // A file that cannot be read now matches no row: its track is greyed until the next scan, and the other tracks are restored.
    private FileStamp? StampOf(string path)
    {
        try
        {
            return _files.GetStamp(path);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    // A hash speaks only for the file it was read from: one changed since then, or while it was read, is read again or matches nothing.
    private string? HashOf(string path, Dictionary<string, (FileStamp Stamp, string Hash)> known)
    {
        if (StampOf(path) is not { } stamp)
        {
            return null;
        }

        if (known.TryGetValue(path, out var read) && read.Stamp == stamp)
        {
            return read.Hash;
        }

        try
        {
            var hash = _files.ComputeSha256(path);
            if (StampOf(path) != stamp)
            {
                return null;
            }

            known[path] = (stamp, hash);
            return hash;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    internal static string? Rebase(string path, string libraryRoot)
    {
        var normalized = path.Replace('\\', '/');
        var at = normalized.LastIndexOf(LibraryMarker, StringComparison.Ordinal);
        if (at < 0)
        {
            return null;
        }

        var rest = normalized[(at + LibraryMarker.Length)..];
        return Path.Combine(libraryRoot, rest.Replace('/', Path.DirectorySeparatorChar));
    }

    private Dictionary<long, List<string>> IndexBySize(string libraryRoot, HashSet<string> claimed)
    {
        var index = new Dictionary<long, List<string>>();
        foreach (var path in _files.EnumerateFiles(libraryRoot))
        {
            if (claimed.Contains(path) || !CollectionPaths.IsInLibrary(path, libraryRoot, checkLinks: true) || StampOf(path) is not { } stamp)
            {
                continue;
            }

            if (!index.TryGetValue(stamp.Size, out var list))
            {
                index[stamp.Size] = list = [];
            }

            list.Add(path);
        }

        return index;
    }
}
