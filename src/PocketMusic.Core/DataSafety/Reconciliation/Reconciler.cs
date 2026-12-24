using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;
using PocketMusic.Core.DataSafety.Publishing;
using PocketMusic.Core.Library;
using PocketMusic.Core.Platform;

namespace PocketMusic.Core.DataSafety.Reconciliation;

/// <summary>
/// Brings every unfinished publication to an end at start (the recovery table of <see cref="ReconcileDecision"/>), removes
/// the app's abandoned <c>.part</c> files from <c>Library/</c> and leaves every other file to the scanner.
/// </summary>
public sealed partial class Reconciler : IStartupReconciliation
{
    private readonly Migrations.TelegramLeftovers? _leftovers;
    private readonly Backup.M3u8Exporter? _playlists;
    private readonly ReplacementJournal? _replacements;
    private readonly FileSwapService? _swaps;
    private readonly Acquisition.DownloadFileReplacement? _downloadRepairs;
    private readonly Metadata.Enrichment.FileRewriter? _rewrites;
    private readonly PublishJournal _journal;
    private readonly Publisher _publisher;
    private readonly IPublishFileSystem _files;
    private readonly IStorageAccess _storage;
    private readonly ILogger<Reconciler> _logger;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly TaskCompletionSource _completion = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>
    /// Creates the reconciliation.
    /// </summary>
    /// <param name="journal">
    /// The publication journal.
    /// </param>
    /// <param name="publisher">
    /// The publisher that finishes the jobs.
    /// </param>
    /// <param name="files">
    /// File operations.
    /// </param>
    /// <param name="storage">
    /// Where the collection folder is and whether it can be reached.
    /// </param>
    /// <param name="logger">
    /// Log.
    /// </param>
    public Reconciler(PublishJournal journal, Publisher publisher, IPublishFileSystem files, IStorageAccess storage, ILogger<Reconciler> logger, ReplacementJournal? replacements = null, Metadata.Enrichment.FileRewriter? rewrites = null, Backup.M3u8Exporter? playlists = null, Acquisition.DownloadFileReplacement? downloadRepairs = null, FileSwapService? swaps = null,
        Migrations.TelegramLeftovers? leftovers = null)
    {
        _leftovers = leftovers;
        _playlists = playlists;
        _replacements = replacements;
        _downloadRepairs = downloadRepairs;
        _swaps = swaps;
        _rewrites = rewrites;
        _journal = journal;
        _publisher = publisher;
        _files = CollectionFileSystem.Of(files, storage);
        _storage = storage;
        _logger = logger;
    }

    /// <inheritdoc />
    public bool IsComplete => _completion.Task.IsCompletedSuccessfully;

    /// <summary>
    /// Completes when the first full reconciliation of this process is done; the publication queue waits for it.
    /// </summary>
    public Task Completion => _completion.Task;

    /// <inheritdoc />
    public async Task ReconcileAsync(CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            // Without access every file would look missing: leave the journal as it is until the access is back.
            if (!_storage.HasCollectionAccess || !_storage.IsMounted)
            {
                return;
            }

            await _journal.LoadReservationsAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                _files.RecoverRename();
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                _logger.LogWarning(e, "A document rename will be retried.");
            }
            IReadOnlyList<string> recovered = [];
            try
            {
                recovered = _replacements?.Recover(_files) ?? [];
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                _logger.LogWarning(e, "Collection replacements will be retried.");
            }
            try
            {
                if (_playlists is not null)
                    await _playlists.RecoverAsync(_storage.CollectionRoot, recovered).ConfigureAwait(false);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                _logger.LogWarning(e, "Playlist recovery will be retried.");
            }
            try
            {
                if (_rewrites is not null && !await _rewrites.RecoverAsync(cancellationToken).ConfigureAwait(false))
                    _logger.LogWarning("Some tag rewrites are still pending after startup recovery.");
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                _logger.LogWarning(e, "Tag rewrite recovery will be retried.");
            }
            foreach (var job in await _journal.GetUnfinishedAsync(cancellationToken).ConfigureAwait(false))
            {
                cancellationToken.ThrowIfCancellationRequested();
                await ReconcileJobAsync(job, cancellationToken).ConfigureAwait(false);
            }

            foreach (var job in await _journal.GetUncleanAsync(cancellationToken).ConfigureAwait(false))
            {
                try
                {
                    await _publisher.CleanupAsync(job).ConfigureAwait(false);
                }
                catch (Exception exception) when (exception is not OperationCanceledException)
                {
                    _logger.LogWarning(exception, "Clean-up of job {Job} failed.", job.Id);
                }
            }

            await SettleReplacementsAsync(cancellationToken).ConfigureAwait(false);

            try { await DeleteAbandonedPartsAsync(cancellationToken).ConfigureAwait(false); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or Microsoft.Data.Sqlite.SqliteException)
            {
                _logger.LogWarning(e, "Abandoned publication parts could not be swept.");
            }
            if (_leftovers is not null)
                await _leftovers.AfterReconciliationAsync().ConfigureAwait(false);
            _completion.TrySetResult();
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// Whether a file name is the hidden temporary file of a publication: <c>.&lt;name&gt;.&lt;audio extension&gt;.part</c>.
    /// </summary>
    /// <param name="fileName">
    /// Name of a file (no folder).
    /// </param>
    /// <returns>
    /// <see langword="true"/> for the app's own temporary file; a <c>.part</c> of another app does not match.
    /// </returns>
    public static bool IsPartName(string fileName)
    {
        return PartName().IsMatch(fileName);
    }

    // A replacement that cannot be settled keeps its row and its files for the next start: the scan and new publications do not wait for it.
    private async Task SettleReplacementsAsync(CancellationToken cancellationToken)
    {
        Func<CancellationToken, Task>?[] steps = [_swaps is null ? null : _swaps.ReconcileAsync, _downloadRepairs is null ? null : _downloadRepairs.ReconcileAsync];
        foreach (var settle in steps.OfType<Func<CancellationToken, Task>>())
        {
            try
            {
                await settle(cancellationToken).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is not (OperationCanceledException or OutOfMemoryException))
            {
                _logger.LogError(exception, "Some file replacements are still pending after startup recovery.");
            }
        }
    }

    private async Task ReconcileJobAsync(PublishJob job, CancellationToken cancellationToken)
    {
        try
        {
            var expected = job.PartSha256 ?? job.SourceSha256;

            // A whole final file settles the job, whatever is left of the .part.
            var final = Inspect(job.TargetPath, expected);
            var part = final == FileFact.Match ? FileFact.Absent : InspectPart(job, expected);

            // The source matters only when neither copy settles the job; one that cannot be looked at does not hold back a whole copy.
            var source = final != FileFact.Match && part != FileFact.Match && _files.FileExists(job.SourcePath);
            var action = ReconcileDecision.Decide(job.State, part, final, source);
            _logger.LogInformation("Reconciling job {Job} ({State}): {Action}", job.Id, job.State, action);
            await _publisher.ContinueAsync(job, action, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            // The row stays unfinished and its path stays reserved; the next start tries again.
            _logger.LogError(exception, "Reconciliation of job {Job} failed.", job.Id);
        }
    }

    private FileFact Inspect(string path, string expectedSha256)
    {
        if (!_files.FileExists(path))
        {
            return FileFact.Absent;
        }

        return _files.ComputeSha256(path) == expectedSha256 ? FileFact.Match : FileFact.Mismatch;
    }

    // A failed read says nothing about the .part. It is given up only for a source that was read and is the recorded one; otherwise it may be
    // the only copy, and the job waits for the next start.
    private FileFact InspectPart(PublishJob job, string expectedSha256)
    {
        try
        {
            return Inspect(job.PartPath, expectedSha256);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            if (Inspect(job.SourcePath, job.SourceSha256) != FileFact.Match)
            {
                throw;
            }

            return FileFact.Mismatch;
        }
    }

    private async Task DeleteAbandonedPartsAsync(CancellationToken cancellationToken)
    {
        var keep = (await _journal.GetUnfinishedAsync(cancellationToken).ConfigureAwait(false))
            .Select(j => j.PartPath)
            .ToHashSet(StringComparer.Ordinal);
        if (_replacements is not null) keep.UnionWith(_replacements.PendingTemporaryPaths());
        if (_swaps is not null) keep.UnionWith(await _swaps.GetReservedPartsAsync(cancellationToken).ConfigureAwait(false));
        foreach (var path in _files.EnumerateFiles(CollectionPaths.Library(_storage.CollectionRoot))
            .Concat(_files.EnumerateFiles(FileSwapService.TrashFolder(_storage.CollectionRoot))))
        {
            if (!IsPartName(Path.GetFileName(path)) || keep.Contains(path) || _journal.IsReserved(path))
            {
                continue;
            }

            try
            {
                _files.Delete(path);
                _logger.LogInformation("Abandoned temporary file deleted: {Path}", path);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                _logger.LogWarning(exception, "{Path} could not be deleted.", path);
            }
        }
    }

    [GeneratedRegex(@"^\..+\.pocketmusic\.part$", RegexOptions.IgnoreCase)]
    private static partial Regex PartName();
}
