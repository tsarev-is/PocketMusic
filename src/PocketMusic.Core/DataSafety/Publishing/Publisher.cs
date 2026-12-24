using PocketMusic.Core.Library.Import;
using Microsoft.Extensions.Logging;
using PocketMusic.Core.DataSafety.Reconciliation;
using PocketMusic.Core.Library;
using PocketMusic.Core.Library.Artwork;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Library.Indexing;
using PocketMusic.Core.Library.Layout;
using PocketMusic.Core.Library.Tags;
using PocketMusic.Core.Platform;

namespace PocketMusic.Core.DataSafety.Publishing;

/// <summary>
/// The publication protocol: every audio file reaches <c>Library/</c> through the journal as
/// <c>copying -> copied -> renamed -> published</c>, and the track appears in the library only in the last transaction.
/// </summary>
public sealed class Publisher
{
    private const int CopyAttempts = 3;
    private const int RenameAttempts = 5;
    private const long MinimumReserve = 64L * 1024 * 1024;

    private readonly PublishJournal _journal;
    private readonly LibraryDbWriter _writer;
    private readonly IPublishFileSystem _files;
    private readonly TagReader _tags;
    private readonly IMediaIndexNotifier _media;
    private readonly IThumbnailQueue _thumbnails;
    private readonly LibraryEvents _events;
    private readonly IStorageAccess _storage;
    private readonly IAppDirectories _directories;
    private readonly ICrashPoint _crash;
    private readonly TimeProvider _time;
    private readonly ILogger<Publisher> _logger;
    private readonly Dictionary<string, Claim> _claims = new(StringComparer.Ordinal);
    private readonly Lock _claimsLock = new();

    /// <summary>
    /// Creates the publisher.
    /// </summary>
    /// <param name="journal">
    /// The publication journal.
    /// </param>
    /// <param name="writer">
    /// The single writer of the library database.
    /// </param>
    /// <param name="files">
    /// File operations.
    /// </param>
    /// <param name="tags">
    /// Tag reader.
    /// </param>
    /// <param name="media">
    /// Tells the system media index about published files.
    /// </param>
    /// <param name="thumbnails">
    /// Queue of cover thumbnails.
    /// </param>
    /// <param name="events">
    /// Library change events.
    /// </param>
    /// <param name="storage">
    /// Where the collection folder is.
    /// </param>
    /// <param name="directories">
    /// Private folders of the app (staging).
    /// </param>
    /// <param name="crash">
    /// Debug crash points.
    /// </param>
    /// <param name="time">
    /// Clock.
    /// </param>
    /// <param name="logger">
    /// Log.
    /// </param>
    public Publisher(
        PublishJournal journal,
        LibraryDbWriter writer,
        IPublishFileSystem files,
        TagReader tags,
        IMediaIndexNotifier media,
        IThumbnailQueue thumbnails,
        LibraryEvents events,
        IStorageAccess storage,
        IAppDirectories directories,
        ICrashPoint crash,
        TimeProvider time,
        ILogger<Publisher> logger)
    {
        _journal = journal;
        _writer = writer;
        _files = CollectionFileSystem.Of(files, storage);
        _tags = tags;
        _media = media;
        _thumbnails = thumbnails;
        _events = events;
        _storage = storage;
        _directories = directories;
        _crash = crash;
        _time = time;
        _logger = logger;
    }

    /// <summary>
    /// Publishes a file: duplicate check, path reservation, copy, rename, tag import in one transaction, clean-up.
    /// </summary>
    /// <param name="request">
    /// The file.
    /// </param>
    /// <param name="cancellationToken">
    /// Stops the copy; the journal row stays and the reconciliation finishes it.
    /// </param>
    /// <returns>
    /// How the publication ended.
    /// </returns>
    public async Task<PublishResult> PublishAsync(PublishRequest request, CancellationToken cancellationToken = default)
    {
        await _writer.Ready.ConfigureAwait(false);
        var stamp = _files.GetStamp(request.SourcePath);
        if (stamp is null)
        {
            return new PublishResult(PublishOutcome.Failed, ErrorCode: PublishCodes.Lost);
        }

        if (request.ExpectedStamp is { } expected && expected != stamp)
        {
            // The file changed after it was seen quiet (while it waited for a worker): it must be quiet again first.
            return new PublishResult(PublishOutcome.SourceChanged, ErrorCode: PublishCodes.SourceChanged);
        }

        TagSnapshot tags;
        string sha256;
        SniffResult sniff;
        try
        {
            sniff = _tags.Sniff(request.SourcePath);
            if (sniff.Status != SniffStatus.Supported)
            {
                return new PublishResult(PublishOutcome.Failed, ErrorCode: sniff.Status == SniffStatus.Unsupported ? PublishCodes.Unsupported : PublishCodes.Unreadable);
            }

            tags = _tags.Read(request.SourcePath, sniff);
            if (request.Hints is { } hints)
            {
                // A file that could not be tagged still gets the artist and title its origin knows.
                tags = hints.Apply(tags, preferSource: sniff.Container == ContainerKind.WebM);
            }

            sha256 = _files.ComputeSha256(request.SourcePath);
        }
        catch (FileNotFoundException)
        {
            return new PublishResult(PublishOutcome.Failed, ErrorCode: PublishCodes.Lost);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning("{Code} The source could not be read: {Reason}", PublishCodes.IoError, exception.Message);
            return new PublishResult(PublishOutcome.Failed, ErrorCode: PublishCodes.IoError);
        }

        // Identical bytes are published one at a time: the second request finds the first one's file.
        using var claim = await ClaimAsync(sha256).ConfigureAwait(false);
        foreach (var existing in await _journal.FindPublishedFilesAsync(sha256).ConfigureAwait(false))
        {
            if (IsWithinReach(existing.Path) && WholeStamp(existing.Path, sha256, stamp.Value.Size) is { } whole
                && await PublishDuplicateAsync(request, tags, sha256, stamp.Value, existing, whole).ConfigureAwait(false) is { } duplicate)
            {
                return duplicate;
            }
        }

        // A file of a compilation without tags goes to «Various Artists»: the rule looks at the library, the batch and the file.
        var facts = TagFacts.From(request.SourcePath, tags);
        await ReadPendingFactsAsync(facts, cancellationToken).ConfigureAwait(false);
        var choice = await _writer.Database.ReadAsync(
            c => CompilationAssembly.ChooseForNewFile(c, LibraryRoot, facts, request.BatchPeers), cancellationToken).ConfigureAwait(false);
        var target = LibraryLayout.GetTargetPath(LibraryRoot, LayoutFor(request.SourcePath, tags, sniff, choice));
        target = WithDirectorySpelling(target);
        var job = await _journal.CreateAsync(request, sha256, stamp.Value.Size, stamp.Value.MtimeMs, target).ConfigureAwait(false);
        return await CopyStepAsync(job, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Publishes a failed job again («Повторить»).
    /// </summary>
    /// <param name="jobId">
    /// The failed job.
    /// </param>
    /// <param name="cancellationToken">
    /// Stops the copy.
    /// </param>
    /// <returns>
    /// How the publication ended; a job that is not failed gives <see cref="PublishOutcome.Failed"/> without a code.
    /// </returns>
    public async Task<PublishResult> RetryAsync(long jobId, CancellationToken cancellationToken = default)
    {
        var job = await _journal.GetAsync(jobId).ConfigureAwait(false);
        if (job is not { State: PublishState.Failed })
        {
            return new PublishResult(PublishOutcome.Failed, jobId);
        }

        job = await _journal.ReopenAsync(job).ConfigureAwait(false);
        return await CopyStepAsync(job, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Brings an unfinished job on according to the facts found on the disk (used by the reconciliation).
    /// </summary>
    /// <param name="job">
    /// The journal row.
    /// </param>
    /// <param name="action">
    /// The decision of <see cref="ReconcileDecision.Decide"/>.
    /// </param>
    /// <param name="cancellationToken">
    /// Stops the copy.
    /// </param>
    /// <returns>
    /// How the publication ended.
    /// </returns>
    public async Task<PublishResult> ContinueAsync(PublishJob job, ReconcileAction action, CancellationToken cancellationToken = default)
    {
        switch (action)
        {
            case ReconcileAction.CleanupOnly:
                var warning = await CleanupAsync(job).ConfigureAwait(false);
                return new PublishResult(PublishOutcome.Published, job.Id, TargetPath: job.TargetPath, Warning: warning);

            case ReconcileAction.PublishFinal:
                DeleteQuietly(job.PartPath);
                if (job.State != PublishState.Renamed)
                {
                    await _journal.SetStateAsync(job.Id, PublishState.Renamed).ConfigureAwait(false);
                    job = job with { State = PublishState.Renamed };
                }

                return await PublishStepAsync(job).ConfigureAwait(false);

            case ReconcileAction.RenamePart:
            case ReconcileAction.RenamePartToNewName:
                return await RenameStepAsync(job, recovering: true, cancellationToken).ConfigureAwait(false);

            case ReconcileAction.RecopyToNewName:
                DeleteQuietly(job.PartPath);
                job = await _journal.RereserveAsync(job).ConfigureAwait(false);
                return await RestartCopyAsync(job, cancellationToken).ConfigureAwait(false);

            case ReconcileAction.Recopy:
                DeleteQuietly(job.PartPath);
                return await RestartCopyAsync(job, cancellationToken).ConfigureAwait(false);

            default:
                DeleteQuietly(job.PartPath);
                return await FailAsync(job, PublishCodes.Lost).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Removes what a published job left: tells the media index, deletes the staging copy or the moved source.
    /// </summary>
    /// <param name="job">
    /// A published journal row.
    /// </param>
    /// <returns>
    /// <see cref="PublishCodes.SourceNotRemoved"/> when the source of a move stays, otherwise <see langword="null"/>.
    /// </returns>
    public async Task<string?> CleanupAsync(PublishJob job)
    {
        if (!job.MediaScanned)
        {
            try
            {
                // The flag is set only when the system confirmed the scan; otherwise the next start tries again.
                var confirmed = _media is IAcknowledgedMediaIndexNotifier acknowledged
                    ? await acknowledged.NotifyChangedAsync([job.TargetPath]).ConfigureAwait(false)
                    : Notify(job.TargetPath);
                if (confirmed)
                {
                    await _journal.MarkMediaScannedAsync(job.Id).ConfigureAwait(false);
                }
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                _logger.LogWarning(exception, "The media index could not be told about {Path}.", job.TargetPath);
            }
        }

        if (job.Cleaned)
        {
            return null;
        }

        string? warning = null;
        var done = true;
        if (job.Staging)
        {
            try
            {
                _files.Delete(job.SourcePath);
                DeleteStagingFolder(job.SourcePath);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                _logger.LogWarning(exception, "Staging of job {Job} could not be deleted.", job.Id);
                done = false;
            }
        }
        else if (job.RemoveSourceAfterPublish && !string.Equals(job.SourcePath, job.TargetPath, StringComparison.Ordinal))
        {
            FileStamp? stamp = null;
            try
            {
                stamp = _files.GetStamp(job.SourcePath);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                _logger.LogWarning(exception, $"{PublishCodes.SourceNotRemoved} The source cannot be looked at now: {job.SourcePath}");
                warning = PublishCodes.SourceNotRemoved;
                done = false;
            }

            if (stamp is { } now)
            {
                if (!SourceIsStillTheTakenFile(job, now))
                {
                    // The owner (or a sync client) changed the file after it was taken: it is not ours to delete.
                    _logger.LogWarning("{Code} The source changed after it was taken and stays: {Path}", PublishCodes.SourceNotRemoved, job.SourcePath);
                    warning = PublishCodes.SourceNotRemoved;
                }
                else if (await HoldsCopyAsync(job).ConfigureAwait(false) is var held && held != true)
                {
                    _logger.LogWarning($"{PublishCodes.SourceNotRemoved} The library has no whole copy outside the trash; the source stays: {job.SourcePath}");
                    warning = PublishCodes.SourceNotRemoved;

                    // A track that left the library for good does not come back: nothing is to be tried again.
                    done = held is null;
                }
                else
                {
                    try
                    {
                        if (_files.GetStamp(job.SourcePath) != now)
                        {
                            throw new IOException("The source changed while the copy in the library was read.");
                        }

                        _files.Delete(job.SourcePath);
                    }
                    catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                    {
                        _logger.LogWarning("{Code} The source stays: {Path} ({Reason})", PublishCodes.SourceNotRemoved, job.SourcePath, exception.Message);
                        warning = PublishCodes.SourceNotRemoved;
                        done = false;
                    }
                }
            }
        }

        if (done)
        {
            await _journal.MarkCleanedAsync(job.Id).ConfigureAwait(false);
        }

        return warning;
    }

    private string LibraryRoot => _storage.LibraryRoot;

    /// <summary>
    /// Whether a path is a plain one in the folder of the music as it is now: a copy anywhere else does not stand in for an incoming file.
    /// </summary>
    private bool IsWithinReach(string path) => CollectionPaths.IsInside(path, LibraryRoot) && !CollectionFileSystem.IsBehindLink(path, LibraryRoot);

    /// <summary>
    /// Whether a track outside the trash has the published file, and the file was read just now and is whole. The tags may have been written
    /// into it since, so it is compared with what the library knows of it and not with the source.
    /// </summary>
    /// <returns>
    /// <see langword="null"/> when the library has given up the file for good.
    /// </returns>
    private async Task<bool?> HoldsCopyAsync(PublishJob job)
    {
        var rows = await _writer.Database.ReadAsync(c => c.Query(
            """
            SELECT f.path, f.size, f.sha256, f.publish_state = 'published'
                AND EXISTS (SELECT 1 FROM track_file tf JOIN track t ON t.id = tf.track_id WHERE tf.file_id = f.id AND t.state = 'active')
            FROM file f WHERE f.id = @f
            """,
            r => (Path: r.GetString(0), Size: r.GetInt64(1), Sha: r.GetStringOrNull(2), Active: r.GetBoolean(3)), ("@f", job.FileId))).ConfigureAwait(false);

        // The number of a file that is gone may have gone to another one: the place or the bytes tell that it is still the published file.
        return rows is not [var copy] || copy.Path != job.TargetPath && copy.Sha != job.SourceSha256 ? null
            : copy is { Active: true, Sha: { } sha } && IsWithinReach(copy.Path)
                && (job.Verified is { } read && read == (StampOf(copy.Path), sha) || IsIntact(copy.Path, sha, copy.Size));
    }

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

    private bool Notify(string path)
    {
        _media.NotifyChanged([path]);
        return true;
    }

    /// <summary>
    /// Whether the file at the path still has the bytes the database remembers for it.
    /// </summary>
    private bool IsIntact(string path, string sha256, long size) => WholeStamp(path, sha256, size) is not null;

    // The stamp the file has when it is whole.
    private FileStamp? WholeStamp(string path, string sha256, long size)
    {
        try
        {
            return _files.GetStamp(path) is { } stamp && stamp.Size == size && _files.ComputeSha256(path) == sha256 && _files.GetStamp(path) == stamp ? stamp : null;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private bool SourceIsStillTheTakenFile(PublishJob job, FileStamp now)
    {
        if (now.Size != job.SourceSize || (job.SourceMtimeMs is { } mtime && now.MtimeMs != mtime))
        {
            return false;
        }

        try
        {
            return _files.ComputeSha256(job.SourcePath) == job.SourceSha256;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private async Task<IDisposable> ClaimAsync(string sha256)
    {
        Claim claim;
        lock (_claimsLock)
        {
            if (!_claims.TryGetValue(sha256, out claim!))
            {
                claim = new Claim();
                _claims[sha256] = claim;
            }

            claim.Users++;
        }

        await claim.Gate.WaitAsync().ConfigureAwait(false);
        return new ClaimLease(this, sha256, claim);
    }

    private void ReleaseClaim(string sha256, Claim claim)
    {
        claim.Gate.Release();
        lock (_claimsLock)
        {
            if (--claim.Users == 0)
            {
                _claims.Remove(sha256);
            }
        }
    }

    private sealed class Claim
    {
        public SemaphoreSlim Gate { get; } = new(1, 1);

        public int Users { get; set; }
    }

    private sealed class ClaimLease(Publisher owner, string sha256, Claim claim) : IDisposable
    {
        private int _released;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _released, 1) == 0)
            {
                owner.ReleaseClaim(sha256, claim);
            }
        }
    }

    // Null when the library gave up its file meanwhile: then the incoming one is published.
    private async Task<PublishResult?> PublishDuplicateAsync(PublishRequest request, TagSnapshot tags, string sha256, FileStamp stamp, (long FileId, string Path) existing,
        FileStamp whole)
    {
        if (request.LinkToTrackId is { } trackId)
        {
            await _journal.LinkTrackAsync(trackId, existing.FileId).ConfigureAwait(false);
        }

        if (await _journal.CreateDuplicateAsync(request, sha256, stamp.Size, stamp.MtimeMs, existing.FileId, existing.Path,
            request.Hints?.Edition is null ? null : tags).ConfigureAwait(false) is not { } job)
        {
            return null;
        }

        if (job.AttachedArtworkHash is { } hash)
            _thumbnails.Enqueue([hash]);
        var warning = await CleanupAsync(job with { Verified = (whole, sha256) }).ConfigureAwait(false);
        var track = job.EditionTrackId ?? await _writer.Database.ReadAsync(c => c.Scalar<long?>(
            """
            SELECT tf.track_id FROM track_file tf JOIN track t ON t.id = tf.track_id WHERE tf.file_id = @f
            ORDER BY t.state = 'active' DESC, tf.is_primary DESC, tf.track_id LIMIT 1
            """, ("@f", existing.FileId))).ConfigureAwait(false);
        _events.Raise(new LibraryChange(job.RestoredTracks, LibraryChangeKind.Restored));
        if (job.EditionTrackId is { } added) _events.Raise(new LibraryChange([added], LibraryChangeKind.Added));
        return new PublishResult(PublishOutcome.Duplicate, job.Id, TargetPath: existing.Path, TrackId: track, Warning: warning) { Verified = (whole, sha256) };
    }

    private async Task<PublishResult> RestartCopyAsync(PublishJob job, CancellationToken cancellationToken)
    {
        if (job.State != PublishState.Copying || job.PartSha256 is not null)
        {
            await _journal.SetStateAsync(job.Id, PublishState.Copying).ConfigureAwait(false);
            job = job with { State = PublishState.Copying };
        }

        return await CopyStepAsync(job, cancellationToken).ConfigureAwait(false);
    }

    private string WithDirectorySpelling(string target) =>
        Path.Combine(new CasePath(_files, LibraryRoot).DirectoryPath(Path.GetDirectoryName(target)!), Path.GetFileName(target));

    private async Task<PublishResult> CopyStepAsync(PublishJob job, CancellationToken cancellationToken)
    {
        var source = _files.GetStamp(job.SourcePath);
        if (source is null)
        {
            return await FailAsync(job, PublishCodes.Lost).ConfigureAwait(false);
        }

        if (job.SourceMtimeMs is { } mtime && (source.Value.Size != job.SourceSize || source.Value.MtimeMs != mtime))
        {
            return await SourceChangedAsync(job).ConfigureAwait(false);
        }

        var needed = job.SourceSize + Math.Max(MinimumReserve, job.SourceSize / 50);
        if (_files.GetFreeSpace(job.TargetPath) < needed)
        {
            return await FailAsync(job, PublishCodes.NoSpace).ConfigureAwait(false);
        }

        string? partSha256 = null;
        for (var attempt = 1; attempt <= CopyAttempts && partSha256 is null; attempt++)
        {
            var copied = false;
            try
            {
                _files.CreateDirectory(Path.GetDirectoryName(job.TargetPath)!);
                var actual = WithDirectorySpelling(job.TargetPath);
                if (actual != job.TargetPath)
                    job = await _journal.RereserveAsync(job, actual).ConfigureAwait(false);

                // Fails when the name is taken, and removes after another failure only what it made itself.
                _files.CopyNew(job.SourcePath, job.PartPath, () => _crash.Reach(CrashSteps.Copying), cancellationToken);
                copied = true;
                var hash = _files.ComputeSha256(job.PartPath);
                if (hash == job.SourceSha256)
                {
                    partSha256 = hash;
                    break;
                }
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                _logger.LogWarning("{Code} Writing {Path} failed: {Reason}", PublishCodes.IoError, job.PartPath, exception.Message);
                if (copied && !IsIntact(job.SourcePath, job.SourceSha256, job.SourceSize))
                {
                    // Neither copy can be read now, and this one may be the whole one: it stays with its row for the next start.
                    return new PublishResult(PublishOutcome.Failed, job.Id, PublishCodes.IoError, job.TargetPath);
                }

                if (copied)
                {
                    DeleteQuietly(job.PartPath);
                }

                var code = _files.GetFreeSpace(job.TargetPath) < job.SourceSize ? PublishCodes.NoSpace : PublishCodes.IoError;
                return await FailAsync(job, code).ConfigureAwait(false);
            }

            DeleteQuietly(job.PartPath);
            var after = _files.GetStamp(job.SourcePath);
            if (after is null)
            {
                return await FailAsync(job, PublishCodes.Lost).ConfigureAwait(false);
            }

            if (job.SourceMtimeMs is { } recorded && (after.Value.Size != job.SourceSize || after.Value.MtimeMs != recorded))
            {
                return await SourceChangedAsync(job).ConfigureAwait(false);
            }
        }

        if (partSha256 is null)
        {
            return await FailAsync(job, PublishCodes.IoError).ConfigureAwait(false);
        }

        await _journal.SetStateAsync(job.Id, PublishState.Copied, partSha256).ConfigureAwait(false);
        job = job with { State = PublishState.Copied, PartSha256 = partSha256 };
        _crash.Reach(CrashSteps.Copied);
        return await RenameStepAsync(job, recovering: false, cancellationToken).ConfigureAwait(false);
    }

    // The row follows the file: until the move succeeds it names the path whose .part is really there, so a stop on the way loses nothing.
    private async Task<PublishResult> RenameStepAsync(PublishJob job, bool recovering, CancellationToken cancellationToken)
    {
        var target = job.TargetPath;
        try
        {
            for (var attempt = 1; ; attempt++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                try
                {
                    _files.Move(job.PartPath, target);
                    break;
                }
                catch (IOException) when (attempt < RenameAttempts && _files.FileExists(target))
                {
                    // Somebody put a file at the final path since the reservation: it is not ours, take the next free name.
                    if (target != job.TargetPath) _journal.Release(target);
                    target = await _journal.ReserveNextAsync(job).ConfigureAwait(false);
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                {
                    _logger.LogWarning($"{PublishCodes.IoError} Renaming {job.PartPath} failed: {exception.Message}");
                    if (!recovering && IsIntact(job.SourcePath, job.SourceSha256, job.SourceSize))
                    {
                        // The source is whole: the owner can try again.
                        DeleteQuietly(job.PartPath);
                        return await FailAsync(job, PublishCodes.IoError).ConfigureAwait(false);
                    }

                    // The .part may be the only copy: it stays with its row, and the next start goes on from here.
                    return new PublishResult(PublishOutcome.Failed, job.Id, PublishCodes.IoError, job.TargetPath);
                }
            }

            job = await _journal.SetRenamedAsync(job, target).ConfigureAwait(false);
        }
        finally
        {
            if (target != job.TargetPath) _journal.Release(target);
        }

        _crash.Reach(CrashSteps.Renamed);
        return await PublishStepAsync(job).ConfigureAwait(false);
    }

    private async Task<PublishResult> PublishStepAsync(PublishJob job)
    {
        FileStamp stamp;
        SniffResult sniff;
        TagSnapshot tags;
        try
        {
            stamp = _files.GetStamp(job.TargetPath) ?? throw new FileNotFoundException("The final file is gone.", job.TargetPath);
            sniff = _tags.Sniff(job.TargetPath);
            tags = _tags.Read(job.TargetPath, sniff);
            if (job.Hints is { } hints)
            {
                tags = hints.Apply(tags, preferSource: sniff.Container == ContainerKind.WebM);
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // The row stays renamed: the next reconciliation tries again.
            _logger.LogWarning("{Code} The published file could not be read: {Reason}", PublishCodes.IoError, exception.Message);
            return new PublishResult(PublishOutcome.Failed, job.Id, PublishCodes.IoError, job.TargetPath);
        }

        var expectedSha256 = job.PartSha256 ?? job.SourceSha256;
        string finalSha256;
        try
        {
            finalSha256 = _files.ComputeSha256(job.TargetPath);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning("{Code} The published file could not be read: {Reason}", PublishCodes.IoError, exception.Message);
            return new PublishResult(PublishOutcome.Failed, job.Id, PublishCodes.IoError, job.TargetPath);
        }

        if (finalSha256 != expectedSha256)
        {
            // A foreign file took the final path after the rename. It is not ours: the source stays, the scanner finds the file,
            // and the audio is published again under the next free name.
            _logger.LogWarning("{Code} The file at {Path} is not the copy that was made; publishing again under a new name.", PublishCodes.IoError, job.TargetPath);
            job = await _journal.RereserveAsync(job with { State = PublishState.Renamed }).ConfigureAwait(false);
            return await RestartCopyAsync(job, CancellationToken.None).ConfigureAwait(false);
        }

        var now = _time.GetUtcNow().ToUnixTimeMilliseconds();
        var request = new IndexRequest(
            new FileFacts(job.TargetPath, stamp.Size, stamp.MtimeMs, sniff),
            tags,
            job.PartSha256 ?? job.SourceSha256,
            new Provenance(job.ProvenanceSource, job.ProvenanceSourceId, job.ProvenanceUrl),
            ReplacesFileId: job.IntoFileId)
        {
            IsOwnTrack = job.IsOwnTrack,
            ReleaseSourceKey = job.Hints?.ReleaseKeyFor(tags),
        };
        var cover = job.Hints?.Cover;
        var (outcome, assembled, coverAttached) = await _writer.ExecuteAsync(c =>
        {
            var albums = CompilationAssembly.AlbumsOf(c, [request]);
            var indexed = LibraryIndexer.Index(c, request, now);
            if (job.Hints?.Edition is { ReleaseMbid: { } mbid } edition)
            {
                var summary = Metadata.Enrichment.EnrichmentStore.Summary(edition.Album, edition.Date);
                c.Execute("""
                    UPDATE enrichment_item SET known_release_mbid=@mbid, cover_pending=1, summary=@summary
                    WHERE file_id=@id AND outcome='pending'
                    """, ("@mbid", mbid), ("@summary", summary), ("@id", indexed.FileId));
            }
            c.Execute(
                "UPDATE publish_job SET state = 'published', file_id = @f, error_code = NULL, updated_at = @now WHERE id = @id",
                ("@f", indexed.FileId), ("@now", now), ("@id", job.Id));
            var compilationChanges = CompilationAssembly.Assemble(c, albums, now);
            var attached = job.Kind == PublishKind.Download && indexed.TrackId is { } track &&
                AlbumCoverPublisher.AttachDownloadArtwork(c, track, cover, _files);
            return (indexed, compilationChanges, attached);
        }).ConfigureAwait(false);
        _journal.Release(job.TargetPath);
        LibraryIndexer.RaiseEvents(_events, [outcome]);
        LibraryIndexer.RaiseAssembled(_events, assembled);
        if (tags.Artwork is { } artwork)
        {
            _thumbnails.Enqueue([artwork.Sha256]);
        }

        if (coverAttached && cover is not null)
            _thumbnails.Enqueue([cover.Image.Sha256]);

        _crash.Reach(CrashSteps.Published);
        job = job with { State = PublishState.Published, FileId = outcome.FileId, Verified = StampOf(job.TargetPath) == stamp ? (stamp, finalSha256) : null };
        var warning = await CleanupAsync(job).ConfigureAwait(false);
        return new PublishResult(PublishOutcome.Published, job.Id, TargetPath: job.TargetPath, TrackId: outcome.TrackId, Warning: warning) { Verified = job.Verified };
    }

    private async Task<PublishResult> FailAsync(PublishJob job, string code)
    {
        await _journal.SetStateAsync(job.Id, PublishState.Failed, errorCode: code).ConfigureAwait(false);
        return new PublishResult(PublishOutcome.Failed, job.Id, code, job.TargetPath);
    }

    // No temporary file of the job is left here: nothing was copied yet, or the copy was removed.
    private async Task<PublishResult> SourceChangedAsync(PublishJob job)
    {
        await _journal.DeleteAsync(job).ConfigureAwait(false);
        return new PublishResult(PublishOutcome.SourceChanged, job.Id, PublishCodes.SourceChanged);
    }

    private void DeleteQuietly(string path)
    {
        try
        {
            _files.Delete(path);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(exception, "{Path} could not be deleted.", path);
        }
    }

    private void DeleteStagingFolder(string sourcePath)
    {
        var folder = Path.GetDirectoryName(sourcePath);
        if (folder is not null
            && !string.Equals(folder, _directories.StagingDirectory, StringComparison.Ordinal)
            && CollectionPaths.IsInside(folder, _directories.StagingDirectory))
        {
            _files.DeleteDirectoryIfEmpty(folder);
        }
    }

    /// <summary>
    /// Reads the tag facts the background pass has not read yet of the files of the new file's album, so that the folder of the new
    /// file is chosen over the whole album. A file that cannot be read now is left to that pass.
    /// </summary>
    private async Task ReadPendingFactsAsync(TagFacts facts, CancellationToken cancellationToken)
    {
        if (!facts.IsCandidate)
        {
            return;
        }

        var pending = await _writer.Database.ReadAsync(c => CompilationAssembly.PendingFilesOf(c, facts.AlbumNorm), cancellationToken).ConfigureAwait(false);
        if (pending.Count == 0)
        {
            return;
        }

        var read = pending.Select(f => (File: f, Facts: TagFacts.TryRead(_tags, f.Path))).Where(r => r.Facts is not null).ToList();
        var now = _time.GetUtcNow().ToUnixTimeMilliseconds();
        var moved = await _writer.ExecuteAsync(
            c =>
            {
                var albums = new HashSet<string>(StringComparer.Ordinal);
                foreach (var (file, known) in read)
                {
                    albums.UnionWith(CompilationAssembly.WriteFacts(c, file.Id, file.Size, file.Mtime, known!, now));
                }

                return CompilationAssembly.Assemble(c, albums, now);
            },
            cancellationToken).ConfigureAwait(false);
        LibraryIndexer.RaiseAssembled(_events, moved);
    }

    private static LayoutRequest LayoutFor(string sourcePath, TagSnapshot tags, SniffResult sniff, NewFileChoice? choice)
    {
        var descriptor = TrackDescriptor.From(sourcePath, tags);
        var extension = Path.GetExtension(sourcePath);
        return new LayoutRequest(
            descriptor.Artists[0].Name,
            descriptor.Title,
            string.IsNullOrEmpty(extension) ? sniff.ContainerName : extension,
            choice?.Choice.Name ?? descriptor.AlbumArtist.Name,
            choice?.Album ?? tags.Album,
            tags.Year,
            tags.TrackNumber,
            tags.DiscNumber,
            tags.DiscTotal ?? 1);
    }
}
