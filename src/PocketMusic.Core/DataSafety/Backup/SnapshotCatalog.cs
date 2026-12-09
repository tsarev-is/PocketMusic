using PocketMusic.Core.Library;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Platform;

namespace PocketMusic.Core.DataSafety.Backup;

/// <summary>
/// The snapshots found in <c>.backup/</c>: parts grouped by the ID in their headers and checked.
/// </summary>
public sealed class SnapshotCatalog
{
    private readonly IPublishFileSystem _files;
    private readonly IMigrationRunner? _migrations;

    /// <summary>
    /// Creates the catalog.
    /// </summary>
    /// <param name="files">
    /// File system.
    /// </param>
    /// <param name="migrations">
    /// The migrations of this app: a part whose database is newer than the latest of them is marked as made by a newer version.
    /// </param>
    public SnapshotCatalog(IPublishFileSystem files, IMigrationRunner? migrations = null)
    {
        _files = files;
        _migrations = migrations;
    }

    /// <summary>
    /// The newest schema version this app can read.
    /// </summary>
    public int SupportedSchema => _migrations?.LatestVersion ?? int.MaxValue;

    /// <summary>
    /// Folder of the backups for a collection.
    /// </summary>
    /// <param name="collectionRoot">
    /// Absolute path of <c>Music/PocketMusic</c>.
    /// </param>
    /// <returns>
    /// Absolute path of <c>.backup/</c>.
    /// </returns>
    public static string BackupDirectory(string collectionRoot)
    {
        return Path.Combine(collectionRoot, CollectionPaths.BackupFolder);
    }

    /// <summary>
    /// Reads and checks every part file of the folder. Parts with an unreadable header cannot be grouped: each becomes its
    /// own entry marked as damaged.
    /// </summary>
    /// <param name="backupDirectory">
    /// Absolute path of <c>.backup/</c>.
    /// </param>
    /// <returns>
    /// Snapshots, newest first; empty when the folder does not exist.
    /// </returns>
    public IReadOnlyList<SnapshotEntry> Scan(string backupDirectory)
    {
        var parts = new List<PartInfo>();
        IEnumerable<string> names;
        try
        {
            names = _files.EnumerateFiles(backupDirectory).ToList();
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return [];
        }

        foreach (var path in names)
        {
            var name = Path.GetFileName(path);
            var part = PartFile.PartOfName(name);
            if (part is null)
            {
                continue;
            }

            var status = PartFile.Check(path, out var header);
            if (status == PartStatus.Ok && header is not null && header.UserVersion > SupportedSchema)
            {
                status = PartStatus.NewerVersion;
            }

            var created = header?.CreatedAt ?? PartFile.TimeOfName(name) ?? DateTimeOffset.UnixEpoch;
            parts.Add(new PartInfo(path, header?.Part ?? part.Value, status, header, created) { SizeBytes = SizeOf(path) });
        }

        var entries = new List<SnapshotEntry>();
        foreach (var group in parts.Where(p => p.Header is not null).GroupBy(p => p.Header!.Id, StringComparer.Ordinal))
        {
            var open = group.Where(p => p.Part == SnapshotPart.Open).OrderByDescending(p => p.Status == PartStatus.Ok).FirstOrDefault();
            var priv = group.Where(p => p.Part == SnapshotPart.Private).OrderByDescending(p => p.Status == PartStatus.Ok).FirstOrDefault();
            priv = CheckAgainstOpen(open, priv);
            entries.Add(new SnapshotEntry(group.Key, group.Max(p => p.CreatedAt), open, priv));
        }

        foreach (var part in parts.Where(p => p.Header is null))
        {
            entries.Add(new SnapshotEntry(
                "unreadable:" + Path.GetFileName(part.Path),
                part.CreatedAt,
                part.Part == SnapshotPart.Open ? part : null,
                part.Part == SnapshotPart.Private ? part : null));
        }

        return entries.OrderByDescending(e => e.CreatedAt).ThenByDescending(e => e.Id, StringComparer.Ordinal).ToList();
    }

    private long? SizeOf(string path)
    {
        try { return _files.GetStamp(path)?.Size; }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { return null; }
    }

    /// <summary>
    /// A private part is whole only when it is the one the open part recorded: the open part holds its SHA-256, so a part with
    /// a changed byte, which the block lengths alone do not show, does not count as a pair without needing a key.
    /// </summary>
    private static PartInfo? CheckAgainstOpen(PartInfo? open, PartInfo? priv)
    {
        if (priv is not { IsOk: true } || open?.Header?.PrivateSha256 is not { } expected)
        {
            return priv;
        }

        try
        {
            using var stream = new FileStream(priv.Path, FileMode.Open, FileAccess.Read, FileShare.Read, 1024 * 1024);
            var actual = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(stream));
            return actual == expected ? priv : priv with { Status = PartStatus.Corrupt };
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return priv with { Status = PartStatus.Corrupt };
        }
    }

    /// <summary>
    /// The snapshot the restore offers first: the newest good pair; when there is none, the newest whole open part
    /// (its private part is missing or damaged, which the preview says).
    /// </summary>
    /// <param name="entries">
    /// The result of <see cref="Scan"/>.
    /// </param>
    /// <returns>
    /// The snapshot, or <see langword="null"/> when nothing can be restored.
    /// </returns>
    public static SnapshotEntry? Preferred(IReadOnlyList<SnapshotEntry> entries)
    {
        return entries.FirstOrDefault(e => e.IsGoodPair) ?? entries.FirstOrDefault(e => e.Open is { IsOk: true });
    }
}

/// <summary>
/// The rule that keeps the last 7 good pairs.
/// </summary>
public static class BackupRetention
{
    /// <summary>
    /// How many good pairs are kept.
    /// </summary>
    public const int KeptPairs = 7;

    /// <summary>
    /// Part files to delete: parts of good pairs beyond the newest <see cref="KeptPairs"/>, and parts that belong to no good
    /// pair and are older than the oldest kept pair. A week of failed private parts therefore deletes no good pair, and a
    /// broken part newer than the oldest kept pair stays for the owner to look at.
    /// </summary>
    /// <param name="entries">
    /// Snapshots, newest first.
    /// </param>
    /// <returns>
    /// Paths of the files to delete.
    /// </returns>
    public static IReadOnlyList<string> FilesToDelete(IReadOnlyList<SnapshotEntry> entries)
    {
        var good = entries.Where(e => e.IsGoodPair).ToList();
        var result = new List<string>();
        foreach (var entry in good.Skip(KeptPairs))
        {
            AddPaths(entry, result);
        }

        if (good.Count > 0)
        {
            var oldestKept = good[Math.Min(good.Count, KeptPairs) - 1];
            foreach (var entry in entries.Where(e => !e.IsGoodPair && IsOlder(e, oldestKept)))
            {
                AddPaths(entry, result);
            }
        }

        return result;
    }

    private static bool IsOlder(SnapshotEntry entry, SnapshotEntry other)
    {
        return entry.CreatedAt < other.CreatedAt
            || (entry.CreatedAt == other.CreatedAt && string.CompareOrdinal(entry.Id, other.Id) < 0);
    }

    private static void AddPaths(SnapshotEntry entry, List<string> result)
    {
        if (entry.Open is not null)
        {
            result.Add(entry.Open.Path);
        }

        if (entry.Private is not null)
        {
            result.Add(entry.Private.Path);
        }
    }
}
