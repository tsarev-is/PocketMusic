using Microsoft.Extensions.Logging;
using PocketMusic.Core.Library.Layout;
using PocketMusic.Core.Platform;

namespace PocketMusic.Core.DataSafety.Publishing;

/// <summary>
/// Replaces documents the storage cannot exchange in one step. The original is never removed before its replacement stands in place and was read
/// there: it waits under a name of its own in the same folder, and a record in private storage tells the next start how to bring it back.
/// </summary>
public sealed class ReplacementJournal(string directory, ICrashPoint crash, ILogger<ReplacementJournal>? logger = null)
{
    // A record without the name of a backup was left by an earlier version, which removed the original first.
    private sealed record Entry(string Step, string Temporary, string Target, string Hash, string Original, string? Backup);
    private const string Ready = "replace-ready";
    private const string BackupSuffix = ".pocketmusic.backup";
    private readonly Lock _gate = new();
    private readonly DocumentJournalFiles<Entry> _records = new(directory, "collection-replace",
        Read,
        (writer, entry) =>
        {
            writer.Write(entry.Step);
            writer.Write(entry.Temporary);
            writer.Write(entry.Target);
            writer.Write(entry.Hash);
            writer.Write(entry.Original);
            if (entry.Backup is not null) writer.Write(entry.Backup);
        }, logger);

    private static Entry Read(BinaryReader reader)
    {
        var entry = new Entry(reader.ReadString(), reader.ReadString(), reader.ReadString(), reader.ReadString(), reader.ReadString(), null);
        return reader.BaseStream.Position == reader.BaseStream.Length
            ? entry
            : entry with { Backup = reader.ReadString() };
    }

    /// <summary>
    /// Hashes both documents and replaces the target with the completed temporary file.
    /// </summary>
    public void Replace(IPublishFileSystem files, string temporary, string target)
    {
        lock (_gate)
        {
            SettlePaths(files, temporary, target);
            var copy = files.GetStamp(temporary) ?? throw new FileNotFoundException("The replacement is missing.", temporary);
            var hash = files.ComputeSha256(temporary);
            var before = files.GetStamp(target);
            Run(files, temporary, target, hash, before is null ? string.Empty : files.ComputeSha256(target), new ReplacementStamps(before, copy), null);
        }
    }

    /// <summary>
    /// Replaces the original after checking here that both documents are still the ones the caller verified. Anything else leaves them alone.
    /// An empty original hash denotes a new target.
    /// </summary>
    public void Replace(IPublishFileSystem files, string temporary, string target, string hash, string original, Func<Action, bool>? exclusively = null)
    {
        lock (_gate)
        {
            foreach (var (journal, entry) in _records.Entries.ToArray())
            {
                // The same replacement was interrupted: it begins anew with its copy instead of losing it.
                if (entry.Temporary != temporary || entry.Target != target || entry.Hash != hash || entry.Original != original) continue;
                if (entry.Backup is not null) Settle(files, journal, entry, keepCopy: true);
                else if (entry.Step == Ready && files.FileExists(target) && files.ComputeSha256(target) == original) _records.Close(journal);
            }

            SettlePaths(files, temporary, target);
            Run(files, temporary, target, hash, original, files.CheckReplacement(temporary, target, hash, original), exclusively);
        }
    }

    private void Run(IPublishFileSystem files, string temporary, string target, string hash, string original, ReplacementStamps seen,
        Func<Action, bool>? exclusively)
    {
        var entry = new Entry(Ready, temporary, target, hash, original, original.Length == 0 ? string.Empty : HiddenName.Beside(target, BackupSuffix));
        var journal = _records.NewPath();
        _records.Save(journal, entry);
        crash.Reach(Ready);
        var touched = false;
        try
        {
            files.ReplaceUnchanged(temporary, target, seen, exclusively, () =>
            {
                touched = true;
                if (original.Length != 0)
                {
                    files.Move(target, entry.Backup!);
                    crash.Reach("original-renamed");
                }

                files.Move(temporary, target);
            });
            crash.Reach("replace-renamed");

            // Stamps cannot tell two documents of the same size and moment apart: both are read where they stand now.
            if (files.ComputeSha256(target) != hash || (original.Length != 0 && files.ComputeSha256(entry.Backup!) != original))
            {
                throw new IOException("The replacement or its original is not the document that was verified.");
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            if (touched) TakeBack(files, journal, entry);
            else _records.Close(journal);
            throw;
        }

        crash.Reach("replace-verified");
        if (original.Length != 0)
        {
            try
            {
                files.Delete(entry.Backup!);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                // The replacement is done. Its record stays and removes the backup at the next start.
                logger?.LogWarning(e, $"The backup of {target} could not be removed yet.");
                return;
            }

            crash.Reach("backup-deleted");
        }

        _records.Close(journal);
    }

    private void TakeBack(IPublishFileSystem files, string journal, Entry entry)
    {
        try
        {
            Settle(files, journal, entry, keepCopy: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            logger?.LogWarning(e, $"The original of {entry.Target} will be brought back later.");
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
            if (Owns(entry, path) || (destination is not null && Owns(entry, destination)))
                Settle(files, journal, entry);
    }

    private static bool Owns(Entry entry, string path) => entry.Temporary == path || entry.Target == path || entry.Backup == path;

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
            return _records.Entries.Values.SelectMany(entry => string.IsNullOrEmpty(entry.Backup) ? [entry.Temporary] : new[] { entry.Temporary, entry.Backup })
                .ToList();
    }

    /// <summary>
    /// Brings an interrupted replacement to an end the bytes of its documents allow: finished when both were verified, taken back otherwise.
    /// </summary>
    private bool Settle(IPublishFileSystem files, string journal, Entry entry, bool keepCopy = false)
    {
        if (entry.Backup is null) return SettleEarlier(files, journal, entry);
        files.RecoverRename();
        var home = entry.Target;
        var settled = entry.Backup.Length != 0 && files.FileExists(entry.Backup)
            ? SettleBackup(files, entry, out home)
            : SettleTarget(files, entry, keepCopy);

        // The copy is of no use once the original it was made from, or the same copy, was read where it stands. Otherwise it is all there is of that sound
        // and stays. Another file that came to its name since is not ours to remove.
        if (!keepCopy && settled is not null && files.FileExists(entry.Temporary) && files.ComputeSha256(entry.Temporary) == entry.Hash
            && files.FileExists(home) && files.ComputeSha256(home) is var kept && (kept == entry.Hash || kept == entry.Original))
        {
            files.Delete(entry.Temporary);
        }

        _records.Close(journal);
        return settled == true;
    }

    // home: where the document of the backup is after it.
    private bool SettleBackup(IPublishFileSystem files, Entry entry, out string home)
    {
        var backup = entry.Backup!;
        home = entry.Target;
        if (!files.FileExists(entry.Target))
        {
            files.Move(backup, entry.Target);
            return true;
        }

        var target = files.ComputeSha256(entry.Target);
        var original = files.ComputeSha256(backup);
        if (target == original || (target == entry.Hash && original == entry.Original))
        {
            files.Delete(backup);
            return true;
        }

        // Only its bytes tell that a document is the copy of this record. Any other one stays where it is, whatever its size and time.
        if (target == entry.Hash && !files.FileExists(entry.Temporary))
        {
            // What the copy replaced was not the file it was made from.
            files.Move(entry.Target, entry.Temporary);
            files.Move(backup, entry.Target);
            return true;
        }

        home = LibraryLayout.NextFreePath(entry.Target, files.FileExists);
        files.Move(backup, home);
        logger?.LogWarning($"Another writer took {entry.Target}. The original was brought back at {home}.");
        return false;
    }

    // Nothing waits under the name of the backup. Null: the copy went where the document has to be.
    private bool? SettleTarget(IPublishFileSystem files, Entry entry, bool keepCopy)
    {
        var target = files.FileExists(entry.Target) ? files.ComputeSha256(entry.Target) : null;
        if (target is not null && (target == entry.Hash || target == entry.Original)) return true;
        if (keepCopy && target is not null) return false;
        if (!files.FileExists(entry.Temporary))
        {
            logger?.LogWarning($"No verified replacement remains for {entry.Target}. Closing its journal.");
            return false;
        }

        if (files.ComputeSha256(entry.Temporary) != entry.Hash) throw new IOException("The replacement failed verification.");
        var place = target is null ? entry.Target : LibraryLayout.NextFreePath(entry.Target, files.FileExists);
        files.Move(entry.Temporary, place);
        if (files.ComputeSha256(place) != entry.Hash) throw new IOException("The replacement failed verification.");
        if (place == entry.Target) return true;
        logger?.LogWarning($"Another writer took {entry.Target}. Recovered the replacement at {place}.");
        return null;
    }

    // An earlier version removed the original first: its verified copy is all there is.
    private bool SettleEarlier(IPublishFileSystem files, string journal, Entry entry)
    {
        var targetHash = files.FileExists(entry.Target) ? files.ComputeSha256(entry.Target) : null;
        var temporaryExists = files.FileExists(entry.Temporary);
        if (targetHash == entry.Hash || (entry.Step == Ready && targetHash == entry.Original))
        {
            // The copy is of no use any more. Another file that came to its name since is not ours to remove.
            if (temporaryExists && files.ComputeSha256(entry.Temporary) == entry.Hash) files.Delete(entry.Temporary);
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
