using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;
using PocketMusic.Core.DataSafety.Publishing;
using PocketMusic.Core.Library;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Platform;

namespace PocketMusic.Core.Metadata.Enrichment;

/// <summary>
/// What happens to the file a rewrite replaces. It is never written over and never deleted at its place: it steps aside under a hidden name, is read
/// there, and after the new file was read in its own place it goes to the previous copies. Whatever cannot be recognised by its hash stays, and the
/// library follows the verified original or says that the file is missing.
/// </summary>
public sealed partial class FileRewriter
{
    /// <summary>
    /// Crash point: the original has stepped aside, nothing stands in its place.
    /// </summary>
    public const string CrashAside = "enrich.aside";

    /// <summary>
    /// Crash point: the original belongs to the previous copies and still waits under its hidden name.
    /// </summary>
    public const string CrashRetired = "enrich.retired";

    private const string AsideSuffix = ".pocketmusic.backup";

    private enum Taken
    {
        Original,
        Held,
        Other,
    }

    private enum Retired
    {
        Done,
        Waits,
        TakenBack,
    }

    /// <summary>
    /// Gives the finished copy its place. A file that stands there steps aside first, and both are read where they stand then.
    /// </summary>
    /// <param name="part">
    /// The finished copy.
    /// </param>
    /// <param name="target">
    /// Its place.
    /// </param>
    /// <param name="sha">
    /// The SHA-256 of the copy.
    /// </param>
    /// <param name="aside">
    /// The hidden name for the original, or <see langword="null"/> when the place is free.
    /// </param>
    /// <param name="original">
    /// The SHA-256 of the original.
    /// </param>
    private void PlaceCopy(string part, string target, string sha, string? aside, string? original)
    {
        if (aside is null)
        {
            _files.Move(part, target);
        }
        else if (!RunUnheld(target, () =>
        {
            _files.Move(target, aside);
            _crash.Reach(CrashAside);
            _files.Move(part, target);
        }))
        {
            throw new FileHeldException();
        }

        if (_files.ComputeSha256(target) != sha || aside is not null && _files.ComputeSha256(aside) != original)
        {
            throw new IOException("The place of the file does not hold its copy, or the file that stepped aside is another one.");
        }
    }

    // Renames the original to its hidden name and reads it there. Another file goes right back.
    private Taken TakeAside(string path, string aside, string sha)
    {
        if (!_files.FileExists(path) || _files.ComputeSha256(path) != sha)
        {
            return Taken.Other;
        }

        if (!RunUnheld(path, () => _files.Move(path, aside)))
        {
            return Taken.Held;
        }

        _crash.Reach(CrashAside);
        if (_files.ComputeSha256(aside) == sha)
        {
            return Taken.Original;
        }

        _files.PutBack(aside, path);
        return Taken.Other;
    }

    /// <summary>
    /// The library has the new file. The original leaves its place now: the one of a fix of names goes to the previous copies; after an ordinary write the
    /// verified duplicate of its sound goes.
    /// </summary>
    /// <param name="job">
    /// The rewrite.
    /// </param>
    /// <param name="edit">
    /// Its tags.
    /// </param>
    /// <param name="target">
    /// The new file.
    /// </param>
    /// <param name="changed">
    /// Gets the paths that changed.
    /// </param>
    /// <param name="token">
    /// Gives up.
    /// </param>
    /// <returns>
    /// Whether the rewrite is over.
    /// </returns>
    private async Task<Retired> RetireOriginalAsync(Job job, TagEdit edit, string target, List<string> changed, CancellationToken token)
    {
        if (job is not { OldSha: { } sha, JournalSha: { } newSha })
        {
            _logger.LogInformation("Nothing is known of the file a rewrite replaced; whatever is at its old path is left alone.");
            return Retired.Done;
        }

        try
        {
            if (job.Aside is null)
            {
                // An earlier version left this journal.
                job = job with { Aside = HiddenName.Beside(job.Old ?? target, AsideSuffix) };
                await SaveJournalAsync(job.FileId, "swapped", target, job.Part, job.Old, newSha, sha, job.Aside).ConfigureAwait(false);
            }

            var aside = job.Aside;
            if (job.Old is { } old && old != target && !_files.FileExists(aside))
            {
                switch (TakeAside(old, aside, sha))
                {
                    case Taken.Held:
                        _logger.LogInformation("The old file of a rewrite is held by the player; it goes when the player lets it go.");
                        return Retired.Waits;
                    case Taken.Other:
                        _logger.LogInformation("The old path of a rewritten file does not hold the original; what is there is left alone.");
                        return Retired.Done;
                }

                changed.Add(old);
            }

            if (_files.GetStamp(aside) is not { } stamp)
            {
                return Retired.Done;
            }

            if (_files.ComputeSha256(aside) != sha)
            {
                _files.PutBack(aside, job.Old ?? target);
                return Retired.Done;
            }

            // The new file is read once more right before the original goes.
            if (!_files.FileExists(target) || _files.ComputeSha256(target) != newSha)
            {
                _logger.LogWarning("MD-001 The new file of a rewrite changed before the original was put away; the original comes back.");
                await SettleSwappedAsync(job with { Target = target }, token).ConfigureAwait(false);
                return Retired.TakenBack;
            }

            if (!edit.Tidy && job.Whole)
            {
                if (!DeleteVerified(aside, sha))
                {
                    return Retired.Waits;
                }
            }
            else
            {
                await _writer.ExecuteAsync(c =>
                {
                    PreviousCopies.Register(c, job.FileId, aside, stamp, sha, newSha, job.Old ?? target, _time.GetUtcNow().ToUnixTimeMilliseconds());
                    c.Execute("UPDATE enrichment_item SET write_old = NULL, write_old_sha = NULL, write_aside = NULL WHERE file_id = @f", ("@f", job.FileId));
                }, CancellationToken.None).ConfigureAwait(false);
                _crash.Reach(CrashRetired);
                await _originals.BringHomeAsync(CancellationToken.None).ConfigureAwait(false);
            }

            if (job.Old is { } gone)
            {
                _files.DeleteDirectoryIfEmpty(Path.GetDirectoryName(gone)!);
            }

            return Retired.Done;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            _logger.LogInformation($"The original of a rewrite could not be put away ({exception.GetType().Name}); the next start does it.");
            return Retired.Waits;
        }
    }

    private async Task SettleAsync(Job job, CancellationToken cancellationToken)
    {
        try
        {
            if (job.State == "swapped")
            {
                await SettleSwappedAsync(job, cancellationToken).ConfigureAwait(false);
                return;
            }

            var known = new KnownFiles(_files);
            if (job.OldSha is not null && !known.Is(job.Path, job.OldSha) && (_files.FileExists(job.Path) || known.Is(job.Part, job.JournalSha)))
            {
                // The original is not at its path, or another file is: the copy with its sound takes a place of its own, and what came is not ours.
                _logger.LogWarning($"MD-001 The original of file {job.FileId} was replaced while its copy was made.");
                var target = job.Target ?? job.Path;
                job = job with { State = "swapped", Target = target, Old = target == job.Path ? null : job.Path };
                await SaveJournalAsync(job.FileId, "swapped", target, job.Part, job.Old, job.JournalSha, job.OldSha).ConfigureAwait(false);
                await SettleSwappedAsync(job, cancellationToken).ConfigureAwait(false);
                return;
            }

            // Nothing of the library was touched: the finished copy goes, the original is whole where it was.
            if (job.Part is not null)
            {
                RemoveCopy(job.Part, job.JournalSha, job.Path, job.OldSha);
            }

            if (job.OldSha is null)
            {
                // An earlier version did not say which file it was: the scanner reads it.
                await ReadAgainAsync(job.FileId).ConfigureAwait(false);
            }

            if (!_files.FileExists(job.Path))
            {
                // The volume is readable and the file is not on it: there is nothing to rewrite, and the scanner reports it as missing.
                await _writer.ExecuteAsync(c => DropWrite(c, job.FileId), CancellationToken.None).ConfigureAwait(false);
                return;
            }

            await SaveJournalAsync(job.FileId, "pending", null, null, null, null, null).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // The row stays: the next start settles it again.
            _logger.LogWarning($"MD-001 A file rewrite could not be settled ({exception.GetType().Name}).");
        }
    }

    // The process ended, or a step failed, while the files changed places. The rewrite goes on when its copy and the original can be recognised by their
    // hashes and the place of the copy is free. Otherwise the original comes back, and the library with it.
    private async Task SettleSwappedAsync(Job job, CancellationToken token)
    {
        var target = job.Target ?? job.Path;
        var home = job.Old ?? target;
        var known = new KnownFiles(_files);
        if (known.Is(target, job.JournalSha))
        {
            await CompleteAsync(job, token).ConfigureAwait(false);
            return;
        }

        if (RescuedBeside(target, job.JournalSha) is { } beside)
        {
            // Another program took the name, and the storage kept the copy beside it.
            await SaveJournalAsync(job.FileId, "swapped", beside, job.Part, job.Old, job.JournalSha, job.OldSha, job.Aside).ConfigureAwait(false);
            await CompleteAsync(job with { Target = beside }, token).ConfigureAwait(false);
            return;
        }

        if (job.Aside is { } name && _files.FileExists(name) && !known.Is(name, job.OldSha))
        {
            // What stepped aside was not the original: it goes back to whoever put it there.
            _files.PutBack(name, home);
        }

        var original = known.Is(job.Aside, job.OldSha) ? job.Aside : known.Is(home, job.OldSha) ? home : RescuedBeside(home, job.OldSha);
        var copied = known.Is(job.Part, job.JournalSha);
        if (copied && original is not null && (original == target || !_files.FileExists(target)))
        {
            try
            {
                var aside = original == target ? job.Aside ?? HiddenName.Beside(target, AsideSuffix) : null;
                if (aside != job.Aside && aside is not null)
                {
                    await SaveJournalAsync(job.FileId, "swapped", target, job.Part, job.Old, job.JournalSha, job.OldSha, aside).ConfigureAwait(false);
                    job = job with { Aside = aside };
                }

                PlaceCopy(job.Part!, target, job.JournalSha!, aside, job.OldSha);
                await CompleteAsync(job, token).ConfigureAwait(false);
                return;
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                _logger.LogInformation($"The copy could not be placed ({exception.GetType().Name}); the original stays and the write is tried again later.");
                known.Forget();
                original = known.Is(job.Aside, job.OldSha) ? job.Aside : known.Is(home, job.OldSha) ? home : RescuedBeside(home, job.OldSha);
                copied = known.Is(job.Part, job.JournalSha);
                if (known.Is(target, job.JournalSha))
                {
                    // It got there after all: the next start goes on from here.
                    return;
                }
            }
        }

        if (original is null && copied)
        {
            // The original is nowhere, and all of its sound is in the copy: it takes the place, or a free name beside a file that is not ours.
            var place = _files.PutBack(job.Part!, target);
            if (_files.ComputeSha256(place) != job.JournalSha)
            {
                throw new IOException("The copy changed on its way to its place.");
            }

            await SaveJournalAsync(job.FileId, "swapped", place, null, null, job.JournalSha, null).ConfigureAwait(false);
            await CompleteAsync(job with { Target = place, Part = null, Old = null, OldSha = null, Aside = null }, token).ConfigureAwait(false);
            return;
        }

        if (original is null)
        {
            _logger.LogWarning($"MD-001 Neither the original of file {job.FileId} nor its copy is where a rewrite left them; the file is reported as missing.");
            await _writer.ExecuteAsync(c =>
            {
                Detach(c, job.FileId, _time.GetUtcNow().ToUnixTimeMilliseconds());
                DropWrite(c, job.FileId);
            }, CancellationToken.None).ConfigureAwait(false);
            RaiseLost(job.TrackId);
            return;
        }

        if (original == job.Aside)
        {
            original = _files.PutBack(original, home);
        }

        if (_files.ComputeSha256(original) != job.OldSha)
        {
            throw new IOException("The original changed on its way back.");
        }

        if (job.Part is not null)
        {
            RemoveCopy(job.Part, job.JournalSha, original, job.OldSha);
        }

        await FollowOriginalAsync(job, original).ConfigureAwait(false);
    }

    // The document with these bytes the storage put beside a name somebody else took.
    private string? RescuedBeside(string place, string? sha) => sha is null || !_files.DirectoryExists(Path.GetDirectoryName(place)!) ? null
        : _files.List(Path.GetDirectoryName(place)!).FirstOrDefault(entry => !entry.IsDirectory && DocumentRenameJournal.IsSuffixed(entry.Path, place)
            && _files.ComputeSha256(entry.Path) == sha)?.Path;

    // The library goes with the verified original, so its track stays what it was, and the write is tried again there.
    private async Task FollowOriginalAsync(Job job, string place)
    {
        var stamp = _files.GetStamp(place) ?? throw new FileNotFoundException(null, place);
        var followed = await _writer.ExecuteAsync(c =>
        {
            if (!FollowOriginal(c, job.FileId, place, stamp, job.OldSha))
            {
                // The library knows the original as another file already.
                Detach(c, job.FileId, _time.GetUtcNow().ToUnixTimeMilliseconds());
                DropWrite(c, job.FileId);
                return false;
            }

            // What followed the new bytes goes back to the ones before.
            FollowFile(c, job with { Old = job.Target ?? job.Path, OldSha = job.JournalSha, JournalSha = job.OldSha }, place, tidy: false);
            c.Execute(
                """
                UPDATE enrichment_item SET write_state = 'pending', write_target = NULL, write_part = NULL, write_old = NULL, write_sha = NULL, write_old_sha = NULL,
                    write_aside = NULL
                WHERE file_id = @f
                """, ("@f", job.FileId));
            return true;
        }, CancellationToken.None).ConfigureAwait(false);
        if (!followed)
        {
            RaiseLost(job.TrackId);
            return;
        }

        _events.Raise(new LibraryChange(job.TrackId is { } track ? [track] : [], LibraryChangeKind.Updated) { PrimaryFilesChanged = true });
        _media.NotifyChanged(new[] { job.Path, job.Target ?? job.Path, place }.Distinct().ToList());
    }

    // The new file belongs to another row now. The original goes back to its name when it stepped aside, and its write is tried again under a free one.
    private async Task KeepOriginalAsync(Job job)
    {
        var place = job.Old ?? job.Path;
        var known = new KnownFiles(_files);
        if (job.Aside is { } aside && known.Is(aside, job.OldSha))
        {
            place = _files.PutBack(aside, place);
        }

        if (known.Is(place, job.OldSha))
        {
            await FollowOriginalAsync(job, place).ConfigureAwait(false);
            return;
        }

        await _writer.ExecuteAsync(c => DropWrite(c, job.FileId), CancellationToken.None).ConfigureAwait(false);
        await ReadAgainAsync(job.FileId).ConfigureAwait(false);
    }

    private void RaiseLost(long? track) => _events.Raise(new LibraryChange(track is { } lost ? [lost] : [], LibraryChangeKind.Missing) { PrimaryFilesChanged = true });

    // The row gives its path up: what is there was not verified. It is in the library again only where the scanner finds a file with its very hash.
    private static void Detach(SqliteConnection c, long fileId, long now) => c.Execute(
        """
        UPDATE file SET path = path || char(0) || 'detached:' || id, publish_state = 'missing', missing_since = coalesce(missing_since, @now)
        WHERE id = @f AND instr(path, char(0)) = 0
        """, ("@now", now), ("@f", fileId));

    // The write is given up. What the owner wrote by hand and no file has yet goes on by itself, for the file it was written for.
    private static void DropWrite(SqliteConnection c, long fileId)
    {
        c.Execute(
            """
            UPDATE enrichment_item SET
                write_state = CASE WHEN EXISTS (SELECT 1 FROM owner_edit WHERE file_id = @f AND edit_tags IS NOT NULL) THEN 'pending' END,
                write_tags = (SELECT edit_tags FROM owner_edit WHERE file_id = @f), write_source = (SELECT edit_source FROM owner_edit WHERE file_id = @f),
                write_target = NULL, write_part = NULL, write_old = NULL, write_sha = NULL, write_old_sha = NULL, write_aside = NULL, write_failures = 0,
                write_automatic = 0
            WHERE file_id = @f
            """, ("@f", fileId));
        c.Execute("UPDATE tidy_name SET undo_pending = 0 WHERE file_id = @f AND undo_pending = 1", ("@f", fileId));
    }
}
