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
/// Verifies staged repairs and resumes their logical replacements using the durable download job ID. A repair an earlier
/// version already installed in place under the old name is finished in place.
/// </summary>
public sealed class DownloadFileReplacement(LibraryDbWriter writer, FileSwapService swaps, IPublishFileSystem files,
    IAudioAnalyzer decoder, DownloadJobStore jobs, IDownloadFiles stagingFiles, IAppDirectories directories,
    IStorageAccess storage, TagReader tags, LibraryEvents events, IMediaIndexNotifier media, CollectionScanGate scanGate,
    ILogger<DownloadFileReplacement> logger)
{
    internal async Task ReconcileAsync(CancellationToken token)
    {
        foreach (var job in await jobs.GetAllAsync().ConfigureAwait(false))
        {
            token.ThrowIfCancellationRequested();
            if (job is not { RepairFileId: not null, State: DownloadState.Publishing, StagedFile: { } staged })
                continue;
            try
            {
                if (!files.FileExists(staged) && await swaps.FindRepairAsync(job.Id, token).ConfigureAwait(false) is null)
                    continue;
                var result = await PublishAsync(job, staged, token).ConfigureAwait(false);
                if (result.IsSuccess)
                {
                    await jobs.ApplyAsync(job.Id, DownloadTrigger.Published,
                        update: j => j with { TrackId = result.TrackId, StagedFile = null, Speed = null }).ConfigureAwait(false);
                    stagingFiles.DeleteTree(job.StagingPath ?? DownloadStaging.Of(directories.StagingDirectory, job.Id));
                }
                else if (result.ErrorCode is PublishCodes.Unsupported or PublishCodes.SourceChanged or PublishCodes.Lost)
                {
                    await jobs.ApplyAsync(job.Id, DownloadTrigger.Fail, DownloadReason.VerificationFailed,
                        j => j with { ErrorDetail = result.ErrorCode }).ConfigureAwait(false);
                }
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or AnalysisEnvironmentException)
            {
                logger.LogWarning(exception, "Could not reconcile repaired download {Job}.", job.Id);
            }
        }
    }

    internal async Task<bool> HasJournalAsync(long id, CancellationToken token) =>
        await swaps.FindRepairAsync(id, token).ConfigureAwait(false) is not null;

    internal async Task<PublishResult> PublishAsync(DownloadJob job, string staged, CancellationToken token = default)
    {
        if (job.RepairTarget is not { } target || job.TrackId is not { } track)
            return Failed(PublishCodes.SourceChanged);
        if (!storage.HasCollectionAccess || !storage.IsMounted)
            return Failed(FileSwapService.Access);

        if (await swaps.FindRepairAsync(job.Id, token).ConfigureAwait(false) is { } existing)
            return await ResultAsync(await swaps.ResumeRepairAsync(existing.Id, token).ConfigureAwait(false), track, token).ConfigureAwait(false);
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
            if (expected is not > 0 || target.Format is { } format && job.FormatId != format)
                return Failed(PublishCodes.Unsupported);
            decoded = await Task.Run(() => decoder.Analyze(staged, token), token).ConfigureAwait(false);
            if (decoded.DurationMs <= 0 || Math.Abs((double)decoded.DurationMs - expected.Value) > 2000
                || stamp is null || stamp != files.GetStamp(staged))
                return Failed(PublishCodes.Unsupported);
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

    private async Task<PublishResult> ResultAsync(FileSwapResult result, long track, CancellationToken token)
    {
        if (!result.Switched)
            return Failed(result.Reason == FileSwapService.Changed ? PublishCodes.SourceChanged : result.Reason ?? PublishCodes.IoError);
        var path = await writer.Database.ReadAsync(c => c.Scalar<string>(
            "SELECT target_path FROM file_swap WHERE id=@id", ("@id", result.Id)), token).ConfigureAwait(false);
        return new(PublishOutcome.Published, TargetPath: path, TrackId: track);
    }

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
