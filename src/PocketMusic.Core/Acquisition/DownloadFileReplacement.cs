using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;
using PocketMusic.Core.Analysis;
using PocketMusic.Core.DataSafety.Publishing;
using PocketMusic.Core.Library;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Library.Scanning;
using PocketMusic.Core.Library.Tags;
using PocketMusic.Core.Platform;

namespace PocketMusic.Core.Acquisition;

/// <summary>
/// Hands verified replacement candidates (repairs, manual and upgrade copies) from staging to the logical replacement journal
/// and resumes them using the durable download job ID. A repair an earlier version already installed in place under the old
/// name is finished in place. A candidate never becomes a new track.
/// </summary>
public sealed class DownloadFileReplacement(LibraryDbWriter writer, FileSwapService swaps, IPublishFileSystem files,
    IAudioAnalyzer decoder, DownloadJobStore jobs, IDownloadFiles stagingFiles, IAppDirectories directories,
    IStorageAccess storage, TagReader tags, LibraryEvents events, IMediaIndexNotifier media, CollectionScanGate scanGate,
    ILogger<DownloadFileReplacement> logger, IReplacementCandidates? candidates = null)
{
    /// <summary>
    /// The code of a candidate whose downloaded copy did not confirm the declared quality.
    /// </summary>
    internal const string QualityNotConfirmed = "quality_not_confirmed";

    /// <summary>
    /// The code of a track of an album replaced whole that waits in staging for the other tracks.
    /// </summary>
    internal const string AlbumWaiting = "album_waiting";

    private int _listening;

    /// <summary>
    /// Follows the journal: once a replacement that came from a download job is final (also when the journal finished an
    /// accepted switch in the background), the row of a candidate that waited for review shows the outcome.
    /// </summary>
    internal void Listen()
    {
        if (Interlocked.Exchange(ref _listening, 1) == 0)
            swaps.DownloadSettled += OnDownloadSettled;
    }

    private void OnDownloadSettled(long job) => _ = Task.Run(async () =>
    {
        try
        {
            await SettleReviewsAsync().ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            logger.LogWarning(exception, "Could not update the row of replacement candidate {Job}.", job);
        }
    });

    internal async Task ReconcileAsync(CancellationToken token)
    {
        // A candidate rejected as another recording whose staging could not be deleted then: the deletion is tried again.
        foreach (var leftover in (await jobs.GetAllAsync().ConfigureAwait(false)).Where(j =>
            j is { IsReplacement: true, State: DownloadState.Imported, Reason: DownloadReason.DifferentRecording, StagedFile: not null }))
        {
            if (DeleteStaging(leftover))
                await jobs.ClearStagedFileAsync(leftover.Id).ConfigureAwait(false);
        }

        // The same for the upgrades, which the lists of the downloads leave out.
        foreach (var leftover in await jobs.GetUpgradeLeftoversAsync(token).ConfigureAwait(false))
        {
            if (DeleteStaging(leftover))
                await jobs.ForgetStagingAsync(leftover.Id).ConfigureAwait(false);
        }

        foreach (var job in (await jobs.GetAllAsync().ConfigureAwait(false)).Concat(await jobs.GetUpgradesAsync(token).ConfigureAwait(false)))
        {
            token.ThrowIfCancellationRequested();
            if (job is not { IsReplacement: true, State: DownloadState.Publishing, StagedFile: { } staged })
                continue;
            try
            {
                var journalled = await swaps.FindRepairAsync(job.Id, token).ConfigureAwait(false) is not null;
                if (!files.FileExists(staged) && !journalled)
                    continue;
                // A candidate the journal has not taken is checked against its track first: a stale one leaves staging.
                if (!journalled && DownloadJobStore.ReasonOf(await jobs.GetTargetStateAsync(job, token).ConfigureAwait(false)) is
                        var stale and not DownloadReason.None
                    && await jobs.CancelReplacementAsync(job.Id, stale).ConfigureAwait(false) is not null)
                {
                    stagingFiles.DeleteTree(job.StagingPath ?? DownloadStaging.Of(directories.StagingDirectory, job.Id));
                    continue;
                }
                var result = await PublishAsync(job, staged, token).ConfigureAwait(false);
                if (result.Outcome == PublishOutcome.Duplicate)
                {
                    await jobs.ApplyAsync(job.Id, DownloadTrigger.AlreadyImported, DownloadReason.AlreadyThisCopy,
                        j => j with { StagedFile = null, Speed = null }).ConfigureAwait(false);
                    stagingFiles.DeleteTree(job.StagingPath ?? DownloadStaging.Of(directories.StagingDirectory, job.Id));
                }
                else if (result.IsSuccess)
                {
                    await jobs.ApplyAsync(job.Id, DownloadTrigger.Published,
                        update: j => j with { TrackId = result.TrackId, StagedFile = null, Speed = null }).ConfigureAwait(false);
                    stagingFiles.DeleteTree(job.StagingPath ?? DownloadStaging.Of(directories.StagingDirectory, job.Id));
                }
                else if (await SettleAsync(job, result).ConfigureAwait(false))
                {
                    // The journal kept the candidate for the owner's review or rejected it: the job ends without an error.
                }
                else if (result.ErrorCode == PublishCodes.SourceChanged
                    && await jobs.CancelReplacementAsync(job.Id, await StaleReasonAsync(job, token).ConfigureAwait(false), check: false)
                        .ConfigureAwait(false) is not null)
                {
                    // The track changed before the switch (the journal refused the version, or it changed before the journal took
                    // the candidate): the candidate stops as stale, not as a failed download.
                    stagingFiles.DeleteTree(job.StagingPath ?? DownloadStaging.Of(directories.StagingDirectory, job.Id));
                }
                else if (result.ErrorCode == FileSwapService.Revoked)
                {
                    // The owner withdrew the consent and the process ended before the work was cancelled: the journal rolled it back.
                    if (await jobs.CancelReplacementAsync(job.Id, DownloadReason.TargetRevoked, check: false).ConfigureAwait(false) is not null)
                        stagingFiles.DeleteTree(job.StagingPath ?? DownloadStaging.Of(directories.StagingDirectory, job.Id));
                }
                else if (result.ErrorCode == PublishCodes.Interrupted)
                {
                    // The staged copy stays; only «Повторить» decodes it again.
                    await jobs.ApplyAsync(job.Id, DownloadTrigger.Fail, DownloadReason.CheckInterrupted,
                        j => j with { ErrorDetail = result.ErrorCode }).ConfigureAwait(false);
                }
                else if (result.ErrorCode is PublishCodes.Unsupported or PublishCodes.SourceChanged or PublishCodes.Lost)
                {
                    await jobs.ApplyAsync(job.Id, DownloadTrigger.Fail, DownloadReason.VerificationFailed,
                        j => j with { ErrorDetail = result.ErrorCode }).ConfigureAwait(false);
                }
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or AnalysisEnvironmentException
                || FileSwapService.IsBadRow(exception))
            {
                logger.LogWarning(exception, "Could not reconcile repaired download {Job}.", job.Id);
            }
        }
        // A review the journal settled at this start (expired, or a switch the owner accepted before the process ended).
        await SettleReviewsAsync(token).ConfigureAwait(false);
    }

    /// <summary>
    /// Ends a candidate the journal kept for the owner's review («Ждёт проверки») or rejected as another recording («Другая
    /// запись, замены нет»). Neither is an error, and neither leaves the job publishing.
    /// </summary>
    /// <param name="job">
    /// The publishing candidate.
    /// </param>
    /// <param name="result">
    /// What <see cref="PublishAsync"/> returned.
    /// </param>
    /// <returns>
    /// <see langword="true"/> when the result was one of the two and the job is settled; otherwise the caller handles it.
    /// </returns>
    internal async Task<bool> SettleAsync(DownloadJob job, PublishResult result)
    {
        switch (result.Outcome)
        {
            case PublishOutcome.AwaitingReview when result.ErrorCode == AlbumWaiting:
                // The album took the staged file over: the track waits for the others of its album, the job is done downloading.
                await jobs.ApplyAsync(job.Id, DownloadTrigger.ReplacementSettled, DownloadReason.AlbumWaiting,
                    j => j with { StagedFile = null, Speed = null, ErrorDetail = null }).ConfigureAwait(false);
                return true;
            case PublishOutcome.Rejected when result.ErrorCode == QualityNotConfirmed:
                var removed = DeleteStaging(job);
                await jobs.ApplyAsync(job.Id, DownloadTrigger.ReplacementSettled, DownloadReason.QualityNotConfirmed,
                    j => j with { Speed = null, ErrorDetail = null, StagedFile = removed ? null : j.StagedFile ?? StagingOf(j) }).ConfigureAwait(false);
                logger.LogInformation("Replacement candidate {Job} did not confirm its quality; nothing is replaced.", job.Id);
                await TellAsync(job, DownloadReason.QualityNotConfirmed).ConfigureAwait(false);
                return true;
            case PublishOutcome.AwaitingReview:
                // The journal owns the staged file now: it stays in staging until the owner decides in «Нужна проверка».
                await jobs.ApplyAsync(job.Id, DownloadTrigger.ReplacementSettled, DownloadReason.AwaitingReview,
                    j => j with { TrackId = result.TrackId ?? j.TrackId, StagedFile = null, Speed = null, ErrorDetail = result.ErrorCode })
                    .ConfigureAwait(false);
                logger.LogInformation("Replacement candidate {Job} waits for review ({Reason}).", job.Id, result.ErrorCode ?? "uncertain");
                // The owner may have decided already, between the review's appearance and this row.
                await SettleReviewsAsync().ConfigureAwait(false);
                await TellAsync(job, DownloadReason.AwaitingReview).ConfigureAwait(false);
                return true;
            case PublishOutcome.Rejected:
                // The rejection keeps no staged file: the candidate leaves staging first. The journal row names the job, so a
                // restart before the row below replays the verdict. A deletion that failed keeps the path for the next start.
                var deleted = DeleteStaging(job);
                await jobs.ApplyAsync(job.Id, DownloadTrigger.ReplacementSettled, DownloadReason.DifferentRecording,
                    j => j with
                    {
                        TrackId = result.TrackId ?? j.TrackId, Speed = null, ErrorDetail = null,
                        StagedFile = deleted ? null : j.StagedFile ?? StagingOf(j),
                    }).ConfigureAwait(false);
                logger.LogInformation("Replacement candidate {Job} is another recording; nothing is replaced.", job.Id);
                if (candidates is not null)
                {
                    try
                    {
                        await candidates.RejectedAsync(job, CancellationToken.None).ConfigureAwait(false);
                    }
                    catch (Exception exception) when (exception is not OutOfMemoryException)
                    {
                        logger.LogWarning(exception, "Could not remember the refusal of replacement candidate {Job}.", job.Id);
                    }
                }

                await TellAsync(job, DownloadReason.DifferentRecording).ConfigureAwait(false);
                return true;
            default:
                return false;
        }
    }

    // The owner pressed «Скачать и заменить» and went on: without a word the old file would go on playing under the same title.
    private async Task TellAsync(DownloadJob job, DownloadReason reason)
    {
        if (candidates is null || !job.IsChosenCopy)
            return;
        try
        {
            // An answer given meanwhile needs no question any more.
            if (reason == DownloadReason.AwaitingReview && !(await swaps.GetReviewsAsync(CancellationToken.None).ConfigureAwait(false)).Any(review =>
                review.DownloadJobId == job.Id && review.Status.State == "review"))
                return;
            await candidates.NotReplacedAsync(job, reason, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            logger.LogWarning(exception, "Could not tell the outcome of replacement candidate {Job}.", job.Id);
        }
    }

    /// <summary>
    /// Updates the candidates that waited for review once the owner decided in «Нужна проверка» (or the decision expired):
    /// «Заменено» or «Оставлен прежний файл». Their staging folders go.
    /// </summary>
    /// <param name="token">
    /// Stops the wait for the database.
    /// </param>
    /// <returns>
    /// A task that completes when the rows are updated.
    /// </returns>
    internal async Task SettleReviewsAsync(CancellationToken token = default)
    {
        foreach (var job in await jobs.SettleReviewsAsync(token).ConfigureAwait(false))
            DeleteStaging(job);
    }

    private string StagingOf(DownloadJob job) => job.StagingPath ?? DownloadStaging.Of(directories.StagingDirectory, job.Id);

    private bool DeleteStaging(DownloadJob job)
    {
        try
        {
            stagingFiles.DeleteTree(StagingOf(job));
            return true;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning(exception, "Could not delete the staging of replacement candidate {Job}.", job.Id);
            return false;
        }
    }

    internal async Task<bool> HasJournalAsync(long id, CancellationToken token) =>
        await swaps.FindRepairAsync(id, token).ConfigureAwait(false) is not null;

    // A journal row that may still switch the file: the job must not record a final failure while it exists.
    internal async Task<bool> HasLiveJournalAsync(long id, CancellationToken token = default) =>
        await swaps.FindRepairAsync(id, token).ConfigureAwait(false) is { State: "review" or "pending" or "switched" or "retired" };

    // Reads (and, when the scanner cleared it, restores) the digest of the track's primary file.
    internal Task<FileSwapVersion?> ReadVersionAsync(long track, CancellationToken token = default) => swaps.GetVersionAsync(track, token);

    private async Task<DownloadReason> StaleReasonAsync(DownloadJob job, CancellationToken token) =>
        await jobs.GetTargetStateAsync(job, token).ConfigureAwait(false) == ReplacementTargetState.Removed
            ? DownloadReason.TargetRemoved : DownloadReason.TargetChanged;

    /// <summary>
    /// Hands a verified candidate to the journal, or resumes the journal row the job already has.
    /// </summary>
    /// <returns>
    /// <see cref="PublishOutcome.Published"/> once the track's primary file is switched, <see cref="PublishOutcome.Duplicate"/>
    /// when the candidate already is that file («Уже эта копия»), <see cref="PublishOutcome.AwaitingReview"/> or
    /// <see cref="PublishOutcome.Rejected"/> after the copy check (<see cref="Unswitched"/>), otherwise a failure with the
    /// journal's code.
    /// </returns>
    internal async Task<PublishResult> PublishAsync(DownloadJob job, string staged, CancellationToken token = default)
    {
        if (job.Replacement is not { } replacement)
            return Failed(PublishCodes.SourceChanged);
        var track = replacement.TrackId;
        if (!storage.HasCollectionAccess || !storage.IsMounted)
            return Failed(FileSwapService.Access);

        if (await swaps.FindRepairAsync(job.Id, token).ConfigureAwait(false) is { } existing)
            return await ResultAsync(await swaps.ResumeRepairAsync(existing.Id, token).ConfigureAwait(false), track, token).ConfigureAwait(false);
        if (replacement.SwapKind != FileSwapKind.Repair)
            return await PublishCandidateAsync(job, replacement, staged, token).ConfigureAwait(false);
        if (job.RepairTarget is not { } target)
            return Failed(PublishCodes.SourceChanged);
        if (await FinishInPlaceAsync(job, target, staged, token).ConfigureAwait(false) is { } installed)
            return installed;

        AudioMeasurements decoded;
        try
        {
            using (var stream = files.OpenRead(staged))
            {
                var sniff = ContainerSniffer.Sniff(stream);
                if (sniff.Container != ContainerKind.WebM
                    || job.RepairCodec is "opus" or "vorbis" && sniff.Codec != job.RepairCodec
                    || !MatroskaIndex.IsIntact(stream, token))
                    return Failed(PublishCodes.Unsupported);
            }
            var stamp = files.GetStamp(staged);
            var expected = job.ExpectedDurationMs;
            if (expected is null)
            {
                // Older queued jobs may have no source duration yet. Use a saved source duration, then the
                // original catalogue duration if the extractor could not supply one for this attempt.
                expected = await writer.Database.ReadAsync(c => c.Scalar<long?>("""
                    SELECT coalesce(
                        (SELECT d.expected_duration_ms FROM download_job d
                         JOIN publish_job p ON p.id=d.publish_job_id WHERE p.file_id=@id AND d.expected_duration_ms>0
                         ORDER BY d.id DESC LIMIT 1), f.duration_ms)
                    FROM file f WHERE f.id=@id
                    """, ("@id", target.FileId)), token).ConfigureAwait(false);
            }
            // The structure check needs the source's duration; without it the copy is not switched.
            if (expected is not > 0 || target.RegularFormat is { } format && job.FormatId != format)
                return Failed(PublishCodes.Unsupported);
            decoded = await Task.Run(() => decoder.Analyze(staged, token), token).ConfigureAwait(false);
            if (decoded.DurationMs <= 0 || Math.Abs((double)decoded.DurationMs - expected.Value) > 2000
                || stamp is null || stamp != files.GetStamp(staged))
                return Failed(PublishCodes.Unsupported);
        }
        catch (InvalidDataException ex) when (DecodeInterruptedException.Is(ex))
        {
            logger.LogWarning("The staged repair {Job} is held back: the app closed while it was decoded.", job.Id);
            return Failed(PublishCodes.Interrupted);
        }
        catch (Exception ex) when (ex is InvalidDataException or NotSupportedException)
        {
            logger.LogWarning(ex, "The staged repair {Job} failed full decoding.", job.Id);
            return Failed(PublishCodes.Unsupported);
        }

        var version = await swaps.PrepareRepairVersionAsync(track, new(target.FileId, target.OriginalSha256), token).ConfigureAwait(false);
        if (version is null) return Failed(storage.HasCollectionAccess && storage.IsMounted ? PublishCodes.SourceChanged : FileSwapService.Access);
        var request = new FileSwapRequest(FileSwapKind.Repair, [new(track, version.Value.Version, staged)])
        {
            DownloadJobId = job.Id,
            ExpectedMtime = version.Value.Mtime,
            RepairMeasurements = decoded,
        };
        return await ResultAsync(await swaps.ReplaceAsync(request, token).ConfigureAwait(false), track, token).ConfigureAwait(false);
    }

    // A manual or upgrade candidate was checked like any download (FinishAsync). Equal bytes are not a replacement; a changed
    // primary file is caught here without staging a journal row, and finally in the journal's switch transaction.
    private async Task<PublishResult> PublishCandidateAsync(DownloadJob job, DownloadReplacement replacement, string staged,
        CancellationToken token)
    {
        if (!files.FileExists(staged)) return Failed(PublishCodes.Lost);
        var hash = files.ComputeSha256(staged);
        var current = await swaps.GetVersionAsync(replacement.TrackId, token).ConfigureAwait(false);
        if (current is null)
            return Failed(storage.HasCollectionAccess && storage.IsMounted ? PublishCodes.SourceChanged : FileSwapService.Access);
        // The expected version first: a candidate for a file that changed is stale, whatever its bytes.
        if (current != replacement.Expected)
            return Failed(PublishCodes.SourceChanged);
        if (current.Sha256 == hash)
        {
            // The indexed digest says the candidate is the track's file. The bytes on disk decide: an edit in place may not
            // have reached the index yet.
            return await PrimaryBytesAsync(replacement.TrackId, current.FileId, token).ConfigureAwait(false) == hash
                ? new(PublishOutcome.Duplicate, TargetPath: null, TrackId: replacement.TrackId)
                : Failed(PublishCodes.SourceChanged);
        }
        var waits = false;
        try
        {
            switch (candidates is null ? CandidateGate.Go : await candidates.BeforeSwapAsync(job, staged, token).ConfigureAwait(false))
            {
                case CandidateGate.NotConfirmed:
                    return new(PublishOutcome.Rejected, ErrorCode: QualityNotConfirmed, TrackId: replacement.TrackId);
                case CandidateGate.Held:
                    waits = true;
                    return new(PublishOutcome.AwaitingReview, ErrorCode: AlbumWaiting, TrackId: replacement.TrackId);
                case CandidateGate.Interrupted:
                    return Failed(PublishCodes.Interrupted);
            }

            var candidate = new FileSwapCandidate(replacement.TrackId, replacement.Expected, staged);
            if (candidates is not null)
            {
                candidate = await candidates.DescribeAsync(job, candidate, token).ConfigureAwait(false);
            }

            var upgrade = replacement.SwapKind == FileSwapKind.Upgrade;
            // A copy of «Заменять автоматически» replaces the file only while its permission is the stored one, as an upgrade does, and only in the
            // work that downloaded it, while its conditions and limits hold (the journal asks the check of the work).
            var automatic = job is { AutoReplace: true, GrantEpoch: not null };
            var chosen = job.IsChosenCopy;
            var request = new FileSwapRequest(replacement.SwapKind, [candidate],
                upgrade ? DownloadJobStore.UpgradeOperation : automatic ? DownloadJobStore.AutoReplaceOperation : null,
                upgrade || automatic ? job.GrantEpoch ?? -1 : null)
            {
                DownloadJobId = job.Id,
                ReviewsOtherRecording = job.FromRecheck,
                // Nobody chose a copy of the recheck or of «Заменять автоматически»: only a sure answer of the copy check replaces the file.
                Chosen = chosen,
                AsksAboutOtherRecording = chosen,
            };
            return await ResultAsync(await swaps.ReplaceAsync(request, token).ConfigureAwait(false), replacement.TrackId, token)
                .ConfigureAwait(false);
        }
        finally
        {
            // What the check did not take (the copy was refused, or the work stopped) is freed. A track of an album is checked later.
            if (!waits) swaps.ForgetMeasured(hash);
        }
    }

    // The digest of the primary file's bytes, read while the track still has that primary file with its indexed stamp; null
    // when the file, its stamp or the track's primary file changed meanwhile.
    private async Task<string?> PrimaryBytesAsync(long track, long fileId, CancellationToken token)
    {
        var primary = await writer.Database.ReadAsync(c => c.Query("""
            SELECT f.path,f.size,f.mtime FROM track_file tf JOIN file f ON f.id=tf.file_id
            WHERE tf.track_id=@track AND tf.is_primary=1 AND f.id=@file AND f.publish_state='published'
            """, r => (Path: r.GetString(0), Stamp: new FileStamp(r.GetInt64(1), r.GetInt64(2))), ("@track", track), ("@file", fileId))
            .SingleOrDefault(), token).ConfigureAwait(false);
        if (primary.Path is null || files.GetStamp(primary.Path) != primary.Stamp) return null;
        var sha = files.ComputeSha256(primary.Path);
        if (files.GetStamp(primary.Path) != primary.Stamp) return null;
        var still = await writer.Database.ReadAsync(c => c.Scalar<long?>(
            "SELECT file_id FROM track_file WHERE track_id=@track AND is_primary=1", ("@track", track)), token).ConfigureAwait(false);
        return still == fileId ? sha : null;
    }

    private async Task<PublishResult> ResultAsync(FileSwapResult result, long track, CancellationToken token)
    {
        if (!result.Switched)
            return Unswitched(result, track);
        var path = await writer.Database.ReadAsync(c => c.Scalar<string>(
            "SELECT target_path FROM file_swap WHERE id=@id", ("@id", result.Id)), token).ConfigureAwait(false);
        return new(PublishOutcome.Published, TargetPath: path, TrackId: track);
    }

    /// <summary>
    /// Maps a journal result that did not switch the file to what the download job does with it.
    /// </summary>
    /// <param name="result">
    /// The journal's result.
    /// </param>
    /// <param name="track">
    /// The candidate's track.
    /// </param>
    /// <returns>
    /// <see cref="PublishOutcome.AwaitingReview"/> for a review with its conflict (or none when the comparison was not certain),
    /// <see cref="PublishOutcome.Rejected"/> for another recording, otherwise a failure with the journal's code.
    /// </returns>
    internal static PublishResult Unswitched(FileSwapResult result, long track) => result switch
    {
        { State: "review", Reason: null or FileSwapService.IsrcConflict or FileSwapService.RecordingConflict } =>
            new(PublishOutcome.AwaitingReview, ErrorCode: result.Reason, TrackId: track),
        { State: "cancelled", Reason: FileSwapService.DifferentRecording } =>
            new(PublishOutcome.Rejected, ErrorCode: FileSwapService.DifferentRecording, TrackId: track),
        _ => Failed(result.Reason == FileSwapService.Changed ? PublishCodes.SourceChanged : result.Reason ?? PublishCodes.IoError),
    };

    // The same-path replacement journal of an earlier version may have put these exact bytes under the damaged copy's name before
    // the process ended. The file row then only catches up with the bytes; nothing goes through the logical journal.
    private async Task<PublishResult?> FinishInPlaceAsync(DownloadJob job, DownloadRepairTarget target, string staged, CancellationToken token)
    {
        var file = await writer.Database.ReadAsync(c => ReadTarget(c, target.FileId), token).ConfigureAwait(false);
        if (file is null || !files.FileExists(staged) || files.GetStamp(file.Path) is not { } stamp) return null;
        var hash = files.ComputeSha256(staged);
        if (file.Sha256 == hash || files.ComputeSha256(file.Path) != hash || files.GetStamp(file.Path) != stamp) return null;
        var audio = tags.Read(file.Path, tags.Sniff(file.Path));
        var tracks = await scanGate.RunAsync(() => writer.ExecuteAsync(c =>
        {
            if (ReadTarget(c, target.FileId) != file || files.GetStamp(file.Path) != stamp) return null;
            c.Execute("UPDATE file_analysis SET content_sha=coalesce(content_sha,@old),priority=1 WHERE file_id=@id",
                ("@old", target.OriginalSha256), ("@id", target.FileId));
            c.Execute("""
                UPDATE file SET sha256=@hash,size=@size,mtime=@mtime,bitrate=@bitrate,duration_ms=@duration,
                    sample_rate=@rate,channels=@channels,bit_depth=@depth WHERE id=@id
                """, ("@id", target.FileId), ("@hash", hash), ("@size", stamp.Size), ("@mtime", stamp.MtimeMs),
                ("@bitrate", audio.Bitrate), ("@duration", audio.DurationMs), ("@rate", audio.SampleRate),
                ("@channels", audio.Channels), ("@depth", audio.BitDepth));
            Lyrics.LyricsRepository.ApplyTags(c, target.FileId, audio.LyricsRead ? audio.Lyrics : null, replaced: true, stamp.MtimeMs,
                DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
            if (audio.DurationMs is { } duration)
                c.Execute("""
                    UPDATE recording SET duration_ms=@duration WHERE (duration_ms IS NULL OR duration_ms=@old)
                        AND id IN (SELECT t.recording_id FROM track t JOIN track_file tf ON tf.track_id=t.id
                            WHERE tf.file_id=@id AND tf.is_primary=1)
                    """, ("@id", target.FileId), ("@duration", duration), ("@old", file.Duration));
            return c.Query("SELECT track_id FROM track_file WHERE file_id=@id ORDER BY is_primary DESC,track_id",
                r => r.GetInt64(0), ("@id", target.FileId));
        }), token).ConfigureAwait(false);
        if (tracks is null) return null;

        events.Raise(new LibraryChange(tracks, LibraryChangeKind.Updated) { ReplacedPath = file.Path });
        try
        {
            media.NotifyChanged([file.Path]);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            logger.LogWarning(exception, "Could not notify the media index of a repaired download.");
        }
        return new(PublishOutcome.Published, TargetPath: file.Path, TrackId: job.TrackId ?? tracks.Select(id => (long?)id).FirstOrDefault());
    }

    private static RepairFile? ReadTarget(SqliteConnection connection, long fileId) => connection.Query(
        "SELECT path,size,mtime,sha256,duration_ms FROM file WHERE id=@id AND publish_state='published'",
        r => new RepairFile(r.GetString(0), new FileStamp(r.GetInt64(1), r.GetInt64(2)), r.GetStringOrNull(3), r.GetInt64OrNull(4)),
        ("@id", fileId)).SingleOrDefault();

    private sealed record RepairFile(string Path, FileStamp Stamp, string? Sha256, long? Duration);

    private static PublishResult Failed(string code) => new(PublishOutcome.Failed, ErrorCode: code);
}
