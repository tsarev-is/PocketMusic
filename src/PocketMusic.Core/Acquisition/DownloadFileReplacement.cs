using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;
using PocketMusic.Core.DataSafety.Publishing;
using PocketMusic.Core.Library;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Library.Scanning;
using PocketMusic.Core.Library.Tags;
using PocketMusic.Core.Platform;

namespace PocketMusic.Core.Acquisition;

/// <summary>
/// Publishes a verified repair through the collection's replacement journal while retaining the file and track rows.
/// </summary>
public sealed class DownloadFileReplacement(LibraryDbWriter writer, IPublishFileSystem files, TagReader tags,
    LibraryEvents events, IMediaIndexNotifier media, DownloadJobStore jobs, IDownloadFiles stagingFiles,
    IAppDirectories directories, PublishJournal journal, CollectionScanGate scanGate, ILogger<DownloadFileReplacement> logger)
{
    internal async Task ReconcileAsync(CancellationToken token)
    {
        foreach (var job in await jobs.GetAllAsync().ConfigureAwait(false))
        {
            token.ThrowIfCancellationRequested();
            if (job is not { RepairFileId: not null, State: DownloadState.Publishing, StagedFile: { } staged }
                || !files.FileExists(staged)) continue;
            try
            {
                var result = await PublishAsync(job, staged, onlyInstalled: true).ConfigureAwait(false);
                if (result.IsSuccess)
                {
                    await jobs.ApplyAsync(job.Id, DownloadTrigger.Published,
                        update: j => j with { TrackId = result.TrackId, StagedFile = null, Speed = null }).ConfigureAwait(false);
                    stagingFiles.DeleteTree(job.StagingPath ?? DownloadStaging.Of(directories.StagingDirectory, job.Id));
                }
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                logger.LogWarning(exception, "Could not reconcile repaired download {Job}.", job.Id);
            }
        }
    }

    internal async Task<PublishResult> PublishAsync(DownloadJob job, string staged, bool onlyInstalled = false)
    {
        using (var stream = files.OpenRead(staged))
        {
            if (ContainerSniffer.Sniff(stream).Container != ContainerKind.WebM || !MatroskaIndex.IsIntact(stream))
                return new(PublishOutcome.Failed, ErrorCode: PublishCodes.Unsupported);
        }
        var audio = tags.Read(staged, tags.Sniff(staged));
        var replacementHash = files.ComputeSha256(staged);

        if (job.RepairTarget is not { FileId: var fileId, OriginalSha256: var expected })
            return new(PublishOutcome.Failed, ErrorCode: PublishCodes.SourceChanged);

        var target = await writer.Database.ReadAsync(c => ReadTarget(c, fileId)).ConfigureAwait(false);
        if (target is null || files.GetStamp(target.Path) is not { } targetStamp)
            return new(PublishOutcome.Failed, ErrorCode: PublishCodes.SourceChanged);

        var current = files.ComputeSha256(target.Path);
        // After a process exit, the journal may already have installed these exact bytes.
        var needsReplacement = current != replacementHash;
        if (needsReplacement && (onlyInstalled || current != expected))
            return new(PublishOutcome.Failed, ErrorCode: PublishCodes.SourceChanged);

        string? temporary = null;
        FileStamp? temporaryStamp = null;
        var handedOff = false;
        List<long>? tracks;
        try
        {
            if (needsReplacement)
            {
                var stagedStamp = files.GetStamp(staged) ?? throw new IOException("The staged repair is missing.");
                if (files.GetFreeSpace(target.Path) < stagedStamp.Size)
                    return new(PublishOutcome.Failed, ErrorCode: PublishCodes.NoSpace);

                var part = PublishJob.PartPathOf(target.Path);
                if (!journal.TryReserveTemporary(part))
                    return new(PublishOutcome.Failed, ErrorCode: PublishCodes.SourceChanged);
                temporary = part;

                files.Copy(staged, part, null, CancellationToken.None);
                temporaryStamp = files.GetStamp(part);
                if (temporaryStamp is null || files.ComputeSha256(part) != replacementHash)
                    return new(PublishOutcome.Failed, ErrorCode: PublishCodes.IoError);
                if (files.ComputeSha256(target.Path) != expected)
                    return new(PublishOutcome.Failed, ErrorCode: PublishCodes.SourceChanged);
            }

            tracks = await scanGate.RunAsync(() => writer.ExecuteAsync(c =>
            {
                if (ReadTarget(c, fileId) != target || files.GetStamp(target.Path) != targetStamp)
                    return null;

                if (temporary is { } part)
                {
                    if (files.GetStamp(part) != temporaryStamp) return null;
                    // The replacement journal owns the verified temporary file from this point on.
                    handedOff = true;
                    files.Replace(part, target.Path, replacementHash, expected);
                }

                var stamp = files.GetStamp(target.Path) ?? throw new IOException("The repaired file is missing.");
                // Queue repaired audio with downloads and give the trigger a digest for an untracked old copy.
                if (target.Sha256 != replacementHash)
                    c.Execute("UPDATE file_analysis SET content_sha=coalesce(content_sha,@old),priority=1 WHERE file_id=@id",
                        ("@old", expected), ("@id", fileId));
                c.Execute("""
                    UPDATE file SET sha256=@hash,size=@size,mtime=@mtime,bitrate=@bitrate,duration_ms=@duration,
                        sample_rate=@rate,channels=@channels,bit_depth=@depth WHERE id=@id
                    """, ("@id", fileId), ("@hash", replacementHash), ("@size", stamp.Size), ("@mtime", stamp.MtimeMs),
                    ("@bitrate", audio.Bitrate), ("@duration", audio.DurationMs), ("@rate", audio.SampleRate),
                    ("@channels", audio.Channels), ("@depth", audio.BitDepth));
                // The lyrics the old copy's tags gave stay with the recording unless the new copy's tags hold their own; the probe
                // takes the new modification time, so no later pass reads the new copy as a file that lost its lyrics tag.
                Lyrics.LyricsRepository.ApplyTags(c, fileId, audio.LyricsRead ? audio.Lyrics : null, replaced: true, stamp.MtimeMs,
                    DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
                if (audio.DurationMs is { } duration)
                    c.Execute("""
                        UPDATE recording SET duration_ms=@duration WHERE (duration_ms IS NULL OR duration_ms=@old)
                            AND id IN (SELECT t.recording_id FROM track t JOIN track_file tf ON tf.track_id=t.id
                                WHERE tf.file_id=@id AND tf.is_primary=1)
                        """, ("@id", fileId), ("@duration", duration), ("@old", target.Duration));
                return c.Query("SELECT track_id FROM track_file WHERE file_id=@id ORDER BY is_primary DESC,track_id",
                    r => r.GetInt64(0), ("@id", fileId));
            })).ConfigureAwait(false);
        }
        finally
        {
            if (temporary is { } part)
            {
                try
                {
                    if (!handedOff && files.FileExists(part)) files.Delete(part);
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                {
                    logger.LogWarning(exception, "Could not remove the temporary copy for repair {Job}.", job.Id);
                }
                finally
                {
                    journal.ReleaseTemporary(part);
                }
            }
        }

        if (tracks is null) return new(PublishOutcome.Failed, ErrorCode: PublishCodes.SourceChanged);
        events.Raise(new LibraryChange(tracks, LibraryChangeKind.Updated) { ReplacedPath = target.Path });
        try
        {
            media.NotifyChanged([target.Path]);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            logger.LogWarning(exception, "Could not notify the media index of a repaired download.");
        }
        return new(PublishOutcome.Published, TargetPath: target.Path, TrackId: job.TrackId ?? tracks.Select(id => (long?)id).FirstOrDefault());
    }

    private static RepairFile? ReadTarget(SqliteConnection connection, long fileId) => connection.Query(
        "SELECT path,size,mtime,sha256,duration_ms FROM file WHERE id=@id AND publish_state='published'",
        r => new RepairFile(r.GetString(0), new FileStamp(r.GetInt64(1), r.GetInt64(2)), r.GetStringOrNull(3), r.GetInt64OrNull(4)),
        ("@id", fileId)).SingleOrDefault();

    private sealed record RepairFile(string Path, FileStamp Stamp, string? Sha256, long? Duration);
}
