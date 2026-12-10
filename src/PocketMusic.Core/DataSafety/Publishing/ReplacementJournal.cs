using Microsoft.Extensions.Logging;
using PocketMusic.Core.Library.Layout;
using PocketMusic.Core.Platform;

namespace PocketMusic.Core.DataSafety.Publishing;

/// <summary>
/// Records each verified replacement separately in private storage before removing its original.
/// </summary>
public sealed class ReplacementJournal(string directory, ICrashPoint crash, ILogger<ReplacementJournal>? logger = null)
{
    private sealed record Entry(string Step, string Temporary, string Target, string Hash, string Original);
    private readonly Lock _gate = new();
    private readonly DocumentJournalFiles<Entry> _records = new(directory, "collection-replace",
        reader => new Entry(reader.ReadString(), reader.ReadString(), reader.ReadString(), reader.ReadString(), reader.ReadString()),
        (writer, entry) =>
        {
            writer.Write(entry.Step);
            writer.Write(entry.Temporary);
            writer.Write(entry.Target);
            writer.Write(entry.Hash);
            writer.Write(entry.Original);
        }, logger);

    /// <summary>
    /// Hashes both documents and replaces the target with the completed temporary file.
    /// </summary>
    public void Replace(IPublishFileSystem files, string temporary, string target) =>
        Replace(files, temporary, target, files.ComputeSha256(temporary),
            files.FileExists(target) ? files.ComputeSha256(target) : string.Empty);

    /// <summary>
    /// Replaces the original using hashes verified by the caller. An empty original hash denotes a new target.
    /// </summary>
    public void Replace(IPublishFileSystem files, string temporary, string target, string hash, string original)
    {
        lock (_gate)
        {
            SettlePaths(files, temporary, target);
            if (!files.FileExists(temporary)) throw new FileNotFoundException("The verified replacement is missing.", temporary);
            var entry = new Entry("replace-ready", temporary, target, hash, original);
            var journal = _records.NewPath();
            _records.Save(journal, entry);
            crash.Reach("replace-ready");
            if (original.Length != 0) files.Delete(target);
            crash.Reach("replace-deleted");
            _records.Save(journal, entry with { Step = "original-removed" });
            crash.Reach("original-removed");
            files.Move(temporary, target);
            crash.Reach("replace-renamed");
            _records.Close(journal);
        }
    }

    /// <summary>
    /// Recovers only operations that own a path about to be mutated.
    /// </summary>
    public void BeforeMutation(IPublishFileSystem files, string path, string? destination = null)
    {
        if (_gate.IsHeldByCurrentThread) return;
        lock (_gate) SettlePaths(files, path, destination);
    }

    private void SettlePaths(IPublishFileSystem files, string path, string? destination)
    {
        foreach (var (journal, entry) in _records.Entries.ToArray())
            if (entry.Temporary == path || entry.Target == path || entry.Temporary == destination || entry.Target == destination)
                Settle(files, journal, entry);
    }

    /// <summary>
    /// Settles each interrupted replacement independently and returns targets whose caller may need to retry.
    /// </summary>
    public IReadOnlyList<string> Recover(IPublishFileSystem files)
    {
        lock (_gate)
        {
            var recovered = new List<string>();
            foreach (var (journal, entry) in _records.Entries.ToArray())
            {
                try
                {
                    if (Settle(files, journal, entry)) recovered.Add(entry.Target);
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                {
                    logger?.LogWarning(e, "Replacement of {Target} will be retried.", entry.Target);
                }
            }
            return recovered;
        }
    }

    internal IReadOnlyList<string> PendingTemporaryPaths()
    {
        lock (_gate)
            return _records.Entries.Select(record => record.Value.Temporary).ToList();
    }

    private bool Settle(IPublishFileSystem files, string journal, Entry entry)
    {
        var targetHash = files.FileExists(entry.Target) ? files.ComputeSha256(entry.Target) : null;
        var temporaryExists = files.FileExists(entry.Temporary);
        if (targetHash == entry.Hash || (entry.Step == "replace-ready" && targetHash == entry.Original))
        {
            if (temporaryExists) files.Delete(entry.Temporary);
        }
        else if (!temporaryExists)
        {
            logger?.LogWarning("No verified replacement remains for {Target}. Closing its journal.", entry.Target);
            _records.Close(journal);
            return false;
        }
        else
        {
            if (files.ComputeSha256(entry.Temporary) != entry.Hash)
                throw new IOException("The replacement failed verification.");
            var destination = targetHash is null ? entry.Target : LibraryLayout.NextFreePath(entry.Target, files.FileExists);
            files.Move(entry.Temporary, destination);
            if (destination != entry.Target)
            {
                logger?.LogWarning("Another writer took {Target}. Recovered the replacement at {Destination}.", entry.Target, destination);
                _records.Close(journal);
                return false;
            }
        }
        _records.Close(journal);
        return true;
    }
}
