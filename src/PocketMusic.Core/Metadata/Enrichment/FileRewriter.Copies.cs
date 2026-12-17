using Microsoft.Extensions.Logging;
using PocketMusic.Core.Library.Tags;
using PocketMusic.Core.Platform;

namespace PocketMusic.Core.Metadata.Enrichment;

/// <summary>
/// The finished copies of the files that are rewritten. A copy is made in the private folder of the app and its hash is in the journal before anything of it
/// appears in the collection, so that what a killed process left there is recognised by its bytes: whatever else has that name is not touched.
/// </summary>
public sealed partial class FileRewriter
{
    // What a copy in the collection is made from, the hash it has to have, and the tags it carries. Whole: the sound, and every tag and picture nobody asked
    // to change, were read again in it.
    private sealed record FinishedCopy(string Source, string Sha, TagSnapshot Tags, bool Whole = true);

    private string StageOf(string part) => Path.Combine(_stage, Path.GetFileName(part));

    /// <summary>
    /// Makes the file with its new tags in the private folder and reads it back.
    /// </summary>
    /// <param name="path">
    /// The file.
    /// </param>
    /// <param name="sha">
    /// The SHA-256 it has.
    /// </param>
    /// <param name="part">
    /// The name the copy gets in the collection.
    /// </param>
    /// <param name="edit">
    /// The new tags.
    /// </param>
    /// <param name="token">
    /// Gives up.
    /// </param>
    /// <returns>
    /// The finished copy.
    /// </returns>
    private FinishedCopy FinishCopy(string path, string sha, string part, TagEdit edit, CancellationToken token)
    {
        var stage = StageOf(part);
        try
        {
            _files.CreateDirectory(_stage);
            _files.CopyNew(path, stage, static () => { }, token);
            if (_files.ComputeSha256(stage) != sha)
            {
                throw new IOException("The copy differs from the file.");
            }

            var before = ContentOf(stage);
            _tagWriter.Write(stage, edit, path);
            var back = _reader.Read(stage, _reader.Sniff(stage));
            if (!edit.IsAlreadyIn(back) || back.ProblemCode is not null || back.ReadInterrupted)
            {
                throw new IOException("The copy does not carry the new tags.");
            }

            var missing = RewriteProof.Missing(before.Content, ContentOf(stage).Content, edit, before.Container);
            if (missing is not null)
            {
                _logger.LogInformation($"A file with new tags is not proven to keep everything of the one before ({missing}); that one is kept.");
            }

            return new FinishedCopy(stage, _files.ComputeSha256(stage), back, missing is null);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or TagsNotWritableException or OperationCanceledException)
        {
            DeleteQuietly(stage);
            throw;
        }
    }

    private (AudioContent? Content, ContainerKind? Container) ContentOf(string path)
    {
        using var stream = _files.OpenRead(path);
        var container = ContainerSniffer.Sniff(stream).Container;
        return (AudioContent.Read(stream, container), container);
    }

    // Puts the finished copy beside its place in the collection, as a new file. The journal names it and its hash already.
    private void PutCopy(FinishedCopy copy, string part, CancellationToken token)
    {
        _files.CopyNew(copy.Source, part, static () => { }, token);
        if (_files.ComputeSha256(part) != copy.Sha)
        {
            throw new IOException("The copy differs from the finished file.");
        }
    }

    /// <summary>
    /// Takes a copy away from the collection, only when all its bytes are the ones the journal recorded and the original it was made from was read at its
    /// path. Another file of that name stays, and so does a copy the process died in the middle of: nothing tells it from the file of somebody else for sure.
    /// </summary>
    /// <param name="part">
    /// The name of the copy.
    /// </param>
    /// <param name="sha">
    /// The SHA-256 the journal recorded for it.
    /// </param>
    /// <param name="original">
    /// Where the original has to be.
    /// </param>
    /// <param name="originalSha">
    /// The SHA-256 of the original.
    /// </param>
    private void RemoveCopy(string part, string? sha, string original, string? originalSha)
    {
        if (_files.GetStamp(part) is { } seen)
        {
            if (sha is null || _files.ComputeSha256(part) != sha)
            {
                _logger.LogWarning("MD-001 A file with the name of an unfinished copy is not that copy; it is left alone.");
            }
            else if (originalSha is null || !_files.FileExists(original) || _files.ComputeSha256(original) != originalSha)
            {
                _logger.LogWarning("MD-001 The original of a copy is not where it was; the copy stays.");
            }
            else
            {
                DeleteUnchanged(part, seen);
            }
        }

        DeleteQuietly(StageOf(part));
    }

    private void RemoveCopyQuietly(string part, string? sha, string original, string? originalSha)
    {
        try
        {
            RemoveCopy(part, sha, original, originalSha);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            _logger.LogDebug(exception, "{Path} could not be deleted.", part);
        }
    }

    private void DeleteUnchanged(string part, FileStamp seen)
    {
        if (_files.GetStamp(part) != seen)
        {
            throw new IOException("The copy changed before it could be removed.");
        }

        _files.Delete(part);
    }

    // What a killed process left in the private folder: no journal needs it once its copies are settled.
    private async Task CleanStageAsync(CancellationToken token)
    {
        await _gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            foreach (var path in _files.EnumerateFiles(_stage).ToList())
            {
                DeleteQuietly(path);
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            _logger.LogDebug(exception, "Unfinished copies could not be listed.");
        }
        finally
        {
            _gate.Release();
        }
    }
}
