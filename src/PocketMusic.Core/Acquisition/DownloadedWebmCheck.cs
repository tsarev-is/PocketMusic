using System.Security.Cryptography;
using Microsoft.Extensions.Logging;
using PocketMusic.Core.Library;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Library.Tags;
using PocketMusic.Core.Platform;

namespace PocketMusic.Core.Acquisition;

/// <summary>
/// Checks old downloaded WebM copies in library order and queues each damaged file through Downloads.
/// </summary>
public sealed class DownloadedWebmCheck(LibraryDbWriter writer, AppStateStore state, IPublishFileSystem files,
    DownloadCoordinator coordinator, LibraryEvents events, ILogger<DownloadedWebmCheck> logger) : IMaintenanceWork
{
    private const string CompletedKey = "downloads.webm-index-check-completed";

    /// <inheritdoc />
    public string Name => "webm-download-check";

    /// <inheritdoc />
    public async Task<IReadOnlyList<long>> NextAsync(long? after, int count, CancellationToken cancellationToken)
    {
        if (await state.IsSetAsync(CompletedKey).ConfigureAwait(false)) return [];
        var batch = await writer.Database.ReadAsync(c => c.Query("""
            SELECT f.id FROM file f WHERE f.id>@after AND f.publish_state='published' AND f.container='webm'
                AND EXISTS (SELECT 1 FROM provenance p WHERE p.file_id=f.id AND p.source='download')
            ORDER BY f.id LIMIT @count
            """, r => r.GetInt64(0), ("@after", after ?? 0), ("@count", count)), cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        if (batch.Count == 0) await state.SetAsync(CompletedKey, "1").ConfigureAwait(false);
        return batch;
    }

    /// <inheritdoc />
    public async Task ProcessAsync(long item, CancellationToken cancellationToken)
    {
        var path = await writer.Database.ReadAsync(c => c.Scalar<string>(
            "SELECT path FROM file WHERE id=@id AND publish_state='published'", ("@id", item)), cancellationToken).ConfigureAwait(false);
        if (path is null) return;

        string hash;
        try
        {
            var stamp = files.GetStamp(path) ?? throw new FileNotFoundException("The downloaded file is missing.", path);
            long? duration = null;
            int bitrate = 0;
            using (var stream = files.OpenRead(path))
            {
                if (!MatroskaIndex.HasHeader(stream)) return;
                if (MatroskaIndex.IsIntact(stream, cancellationToken))
                {
                    if (MatroskaIndex.DurationMs(stream) is not { } length) return;
                    duration = length;
                    bitrate = MatroskaIndex.AverageBitrateKbps(stream.Length, length);
                    hash = string.Empty;
                }
                else
                {
                    stream.Position = 0;
                    hash = Convert.ToHexStringLower(await SHA256.HashDataAsync(stream, cancellationToken).ConfigureAwait(false));
                }
            }

            if (files.GetStamp(path) != stamp) return;
            if (duration is { } knownDuration)
            {
                await RefreshTechnicalFieldsAsync(item, path, stamp, knownDuration, bitrate, cancellationToken).ConfigureAwait(false);
                return;
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning(exception, "Could not check the downloaded WebM file {FileId}.", item);
            return;
        }

        await coordinator.EnqueueRepairAsync(item, path, hash, cancellationToken).ConfigureAwait(false);
    }

    private async Task RefreshTechnicalFieldsAsync(long fileId, string path, FileStamp stamp, long duration, int bitrate,
        CancellationToken token)
    {
        var tracks = await writer.ExecuteAsync<List<long>>(c =>
        {
            if (files.GetStamp(path) != stamp) return [];
            var updated = c.Execute("""
                UPDATE file SET duration_ms=@duration,bitrate=@bitrate
                WHERE id=@id AND path=@path AND size=@size AND mtime=@mtime AND publish_state='published'
                    AND (duration_ms IS NOT @duration OR bitrate IS NOT @bitrate)
                """, ("@id", fileId), ("@path", path), ("@size", stamp.Size), ("@mtime", stamp.MtimeMs),
                ("@duration", duration), ("@bitrate", bitrate));
            return updated > 0
                ? c.Query("SELECT track_id FROM track_file WHERE file_id=@id", r => r.GetInt64(0), ("@id", fileId))
                : [];
        }, token).ConfigureAwait(false);
        events.Raise(new LibraryChange(tracks, LibraryChangeKind.Updated));
    }
}
