using System.Security.Cryptography;
using Microsoft.Extensions.Logging;
using PocketMusic.Core.Library.Layout;
using PocketMusic.Core.Platform;

namespace PocketMusic.Core.Library.Import;

/// <summary>
/// What an intake produced.
/// </summary>
/// <param name="BatchId">
/// The new batch; 0 when there was nothing to take.
/// </param>
/// <param name="ItemIds">
/// The items, in the order of the sources.
/// </param>
public sealed record IntakeResult(long BatchId, IReadOnlyList<long> ItemIds);

/// <summary>
/// Receives files offered by «Поделиться» and «Добавить файлы»: records the batch, then copies every stream into the app's
/// staging folder at once (the temporary access to a <c>content://</c> address ends with the receiving task), hashing the bytes
/// on the way and flushing the copy to the disk.
/// </summary>
public sealed class ImportIntake
{
    private const long MinimumReserve = 16L * 1024 * 1024;

    private readonly ImportStore _store;
    private readonly IImportStreams _streams;
    private readonly IStagingWriter _writer;
    private readonly IPublishFileSystem _files;
    private readonly IAppDirectories _directories;
    private readonly ILogger<ImportIntake> _logger;

    /// <summary>
    /// Creates the intake.
    /// </summary>
    /// <param name="store">
    /// The import tables.
    /// </param>
    /// <param name="streams">
    /// Opens the data of an address.
    /// </param>
    /// <param name="writer">
    /// Writes a staging file and flushes it.
    /// </param>
    /// <param name="files">
    /// File operations (free space, deletion).
    /// </param>
    /// <param name="directories">
    /// The app's private folders.
    /// </param>
    /// <param name="logger">
    /// Log.
    /// </param>
    public ImportIntake(
        ImportStore store,
        IImportStreams streams,
        IStagingWriter writer,
        IPublishFileSystem files,
        IAppDirectories directories,
        ILogger<ImportIntake> logger)
    {
        _store = store;
        _streams = streams;
        _writer = writer;
        _files = files;
        _directories = directories;
        _logger = logger;
    }

    /// <summary>
    /// Folder of the staging copies of one batch.
    /// </summary>
    /// <param name="batchId">
    /// The batch.
    /// </param>
    /// <returns>
    /// Absolute path under the staging folder.
    /// </returns>
    public string BatchFolder(long batchId)
    {
        return Path.Combine(_directories.StagingDirectory, "import", batchId.ToString(System.Globalization.CultureInfo.InvariantCulture));
    }

    /// <summary>
    /// Records a batch and copies its files into staging, one after another. A file that cannot be read fails alone.
    /// </summary>
    /// <param name="origin">
    /// <see cref="ImportOrigin.Share"/> or <see cref="ImportOrigin.Picker"/>.
    /// </param>
    /// <param name="sources">
    /// The files offered.
    /// </param>
    /// <param name="cancellationToken">
    /// Stops the copying; the items that were not copied stay <see cref="ImportItemState.Receiving"/> and fail at the next start.
    /// </param>
    /// <param name="settled">
    /// Told the address of a file as soon as it is staged, or as its failure is recorded.
    /// </param>
    /// <returns>
    /// The batch and its items; the items that were received are <see cref="ImportItemState.Staged"/>.
    /// </returns>
    public async Task<IntakeResult> ReceiveAsync(ImportOrigin origin, IReadOnlyList<ImportSource> sources, CancellationToken cancellationToken = default, Action<string>? settled = null)
    {
        if (sources.Count == 0)
        {
            return new IntakeResult(0, []);
        }

        var (batchId, itemIds) = await _store.CreateBatchAsync(
            origin,
            sources.Select(s => new NewImportItem(string.IsNullOrWhiteSpace(s.DisplayName) ? string.Empty : DisplayNameOf(s), s.Reference, s.Size, ImportItemState.Receiving) { InboxModified = s.InboxModified }).ToList()).ConfigureAwait(false);
        for (var i = 0; i < sources.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            await ReceiveOneAsync(batchId, itemIds[i], sources[i], cancellationToken).ConfigureAwait(false);
            settled?.Invoke(sources[i].Reference);
        }

        return new IntakeResult(batchId, itemIds);
    }

    /// <summary>
    /// The suffix of a copy that is still being written. A file with it is never complete.
    /// </summary>
    public const string PartSuffix = ".part";

    private async Task ReceiveOneAsync(long batchId, long itemId, ImportSource source, CancellationToken cancellationToken)
    {
        // The folder of the item is the record of its copy: the path is saved before any byte is written, the data goes to a
        // <name>.part file, and only a complete, flushed file gets its real name. A kill at any step leaves either a part file
        // (the copy was not finished) or a finished file in a folder the item knows.
        var path = StagingPathOf(batchId, itemId, DisplayNameOf(source));
        var part = path + PartSuffix;
        try
        {
            await _store.SetStagingPathAsync(itemId, path).ConfigureAwait(false);
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            long size;
            using (var stream = _streams.OpenRead(source.Reference))
            {
                size = _writer.Write(stream, part, chunk => hash.AppendData(chunk.Span), cancellationToken);
            }

            _files.Move(part, path);
            var sha256 = Convert.ToHexStringLower(hash.GetHashAndReset());

            // Looking for another copy of the same bytes and the new state are one transaction.
            if (await _store.StageOrDuplicateAsync(itemId, path, sha256, size).ConfigureAwait(false))
            {
                // The same bytes already wait in staging: one copy is enough, and the counter of waiting files does not grow.
                DeleteQuietly(path);
                DeleteFolderQuietly(path);
            }
        }
        catch (OperationCanceledException)
        {
            // The item stays «receiving» with its partial file: the recovery at the next start fails it and deletes the file.
            throw;
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            _logger.LogWarning("{Code} The file could not be received ({Reason}): {Name}", ImportReasons.ReceiveFailed, exception.Message, source.DisplayName);
            DeleteQuietly(part);
            DeleteQuietly(path);
            DeleteFolderQuietly(path);
            var noSpace = exception is IOException && SafeFreeSpace(path) < Math.Max(MinimumReserve, source.Size ?? 0);
            await _store.SetStateAsync(
                itemId,
                ImportItemState.Failed,
                noSpace ? ImportReasons.NoSpace : ImportReasons.ReceiveFailed,
                clearStaging: true).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// The path of the staging copy of an item: <c>staging/import/&lt;batch&gt;/&lt;item&gt;-&lt;random&gt;/&lt;name&gt;</c>. The random part makes
    /// the path unique for ever, so that a journal row of the file cannot be taken for another one when row numbers are used again.
    /// </summary>
    /// <param name="batchId">
    /// The batch.
    /// </param>
    /// <param name="itemId">
    /// The item.
    /// </param>
    /// <param name="displayName">
    /// Name the sender gave.
    /// </param>
    /// <returns>
    /// Absolute path.
    /// </returns>
    public string StagingPathOf(long batchId, long itemId, string displayName)
    {
        var extension = Path.GetExtension(displayName).ToLowerInvariant();
        if (extension.Length > 8 || extension.Contains(' '))
        {
            extension = string.Empty;
        }

        var stem = Path.GetFileNameWithoutExtension(displayName);
        return Path.Combine(
            BatchFolder(batchId),
            itemId.ToString(System.Globalization.CultureInfo.InvariantCulture) + "-" + Guid.NewGuid().ToString("N")[..8],
            LibraryLayout.SanitizeComponent(stem, extension));
    }

    private static string DisplayNameOf(ImportSource source)
    {
        var name = Path.GetFileName(source.DisplayName.Replace('\\', '/'));
        return string.IsNullOrWhiteSpace(name) ? "file" : name;
    }

    private long SafeFreeSpace(string path)
    {
        try
        {
            return _files.GetFreeSpace(path);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return long.MaxValue;
        }
    }

    private void DeleteQuietly(string path)
    {
        try
        {
            // A copy that was never written (the failure came before the first byte) is nothing to delete and nothing to report.
            if (_files.FileExists(path))
            {
                _files.Delete(path);
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(exception, "{Path} could not be deleted.", path);
        }
    }

    private void DeleteFolderQuietly(string path)
    {
        try
        {
            if (Path.GetDirectoryName(path) is { } folder)
            {
                _files.DeleteDirectoryIfEmpty(folder);
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            _logger.LogDebug(exception, "{Path} could not be removed.", path);
        }
    }
}
