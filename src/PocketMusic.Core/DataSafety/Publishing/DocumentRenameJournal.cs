using Microsoft.Extensions.Logging;
using PocketMusic.Core.Library;
using PocketMusic.Core.Library.Layout;
using PocketMusic.Core.Platform;

namespace PocketMusic.Core.DataSafety.Publishing;

/// <summary>
/// Identifies the verified temporary file across a provider rename, including a rename that
/// completed inside the provider just before the app process was killed.
/// </summary>
public readonly record struct DocumentIdentity(long Device, long Inode, long Size);

/// <summary>
/// Renames and identifies documents within one provider directory.
/// </summary>
public interface IDocumentRenames
{
    /// <summary>
    /// Returns the provider file identity, or null if the document is missing.
    /// </summary>
    DocumentIdentity? Identify(string path);
    /// <summary>
    /// Lists the files directly inside the supplied folder.
    /// </summary>
    IEnumerable<string> Siblings(string folder);
    /// <summary>
    /// Renames a document and returns its actual path, including any suffix assigned by the provider.
    /// </summary>
    string Rename(string from, string to);
}

/// <summary>
/// Remembers which document was being renamed until its display name has been checked.
/// A provider-assigned suffix can then be undone without touching another writer's file.
/// </summary>
public sealed class DocumentRenameJournal(string directory, ICrashPoint crash, ILogger<DocumentRenameJournal>? logger = null)
{
    private readonly Lock _gate = new();
    private sealed record Entry(string From, string To, DocumentIdentity Identity);
    private readonly DocumentJournalFiles<Entry> _records = new(directory, "collection-rename",
        reader => new Entry(reader.ReadString(), reader.ReadString(), new DocumentIdentity(reader.ReadInt64(), reader.ReadInt64(), reader.ReadInt64())),
        (writer, entry) =>
        {
            writer.Write(entry.From);
            writer.Write(entry.To);
            writer.Write(entry.Identity.Device);
            writer.Write(entry.Identity.Inode);
            writer.Write(entry.Identity.Size);
        }, logger);

    /// <summary>
    /// Journals the source identity and verifies the returned document name.
    /// </summary>
    public void Move(IDocumentRenames documents, string from, string to)
    {
        lock (_gate)
        {
            BeforeMutation(documents, from, to);
            var identity = documents.Identify(from) ?? throw new FileNotFoundException(null, from);
            var journal = _records.NewPath();
            _records.Save(journal, new Entry(from, to, identity));
            crash.Reach("document-rename-ready");
            var actual = documents.Rename(from, to);
            crash.Reach("document-renamed");
            DocumentRename.Check(to, actual, () =>
            {
                if (documents.Rename(actual, from) != from) return false;
                crash.Reach("document-name-restored");
                _records.Close(journal);
                return true;
            });
            _records.Close(journal);
        }
    }

    /// <summary>
    /// Resolves an interrupted rename using the recorded identity.
    /// </summary>
    public void Recover(IDocumentRenames documents)
    {
        lock (_gate)
        {
            foreach (var (journal, entry) in _records.Entries.ToArray())
            {
                try { Settle(documents, journal, entry); }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                {
                    logger?.LogWarning(e, "Document rename to {Target} will be retried.", entry.To);
                }
            }
        }
    }

    /// <summary>
    /// Settles an interrupted rename before one of its paths is reused.
    /// </summary>
    public void BeforeMutation(IDocumentRenames documents, string path, string? destination = null)
    {
        lock (_gate)
        {
            foreach (var (journal, entry) in _records.Entries.ToArray())
                if (entry.From == path || entry.To == path || entry.From == destination || entry.To == destination)
                    Settle(documents, journal, entry);
        }
    }

    private void Settle(IDocumentRenames documents, string journal, Entry entry)
    {
        var (from, to, identity) = entry;
        // At either intended name the higher-level journal can already recognise the file.
        if (documents.Identify(from) != identity && documents.Identify(to) != identity)
        {
            var folder = Path.GetDirectoryName(to)!;
            foreach (var sibling in documents.Siblings(folder))
            {
                if (!IsSuffixed(sibling, to) && !IsSuffixed(sibling, from)) continue;
                if (documents.Identify(sibling) != identity) continue;
                var preserved = documents.Identify(from) is null ? documents.Rename(sibling, from) : sibling;
                if (preserved != from)
                {
                    var free = LibraryLayout.NextFreePath(to, path => path != preserved && documents.Identify(path) is not null);
                    if (free != preserved) preserved = documents.Rename(preserved, free);
                    logger?.LogWarning("The temporary name {Source} was taken. Preserved the renamed document at {Path}.", from, preserved);
                }
                break;
            }
        }
        _records.Close(journal);
    }

    /// <summary>
    /// Checks for a numeric conflict suffix inserted before the extension.
    /// </summary>
    public static bool IsSuffixed(string path, string original)
    {
        var prefix = Path.GetFileNameWithoutExtension(original) + " (";
        var stem = Path.GetFileNameWithoutExtension(path);
        return Path.GetExtension(path) == Path.GetExtension(original) && stem.StartsWith(prefix, StringComparison.Ordinal)
            && stem.EndsWith(')') && int.TryParse(stem.AsSpan(prefix.Length, stem.Length - prefix.Length - 1), out _);
    }
}
