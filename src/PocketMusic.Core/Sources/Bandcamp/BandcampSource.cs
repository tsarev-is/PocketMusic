using System.Threading.Channels;
using System.Net;
using System.Runtime.CompilerServices;
using PocketMusic.Core.Acquisition;
using PocketMusic.Core.Metadata.Outbound;

namespace PocketMusic.Core.Sources.Bandcamp;

/// <summary>
/// Transfers Bandcamp audio to the acquisition pipeline's private staging directory.
/// </summary>
public sealed class BandcampSource(BandcampClient client, IDownloadFiles files) : ISource
{
    /// <inheritdoc />
    public SourceCapabilities Capabilities => SourceCapabilities.Resolve | SourceCapabilities.Download;

    /// <inheritdoc />
    public bool Handles(OutboundProvider provider) => provider == OutboundProvider.Bandcamp;

    /// <inheritdoc />
    public async IAsyncEnumerable<EngineEvent> RunAsync(DownloadUnit unit, string stagingRoot, string version,
        [EnumeratorCancellation] CancellationToken token)
    {
        var intent = unit.Intent;
        var albums = new Dictionary<(string Band, string Album), BandcampRelease?>();
        foreach (var job in unit.Tracks)
        {
            var (release, track) = await ResolveAsync(job, intent, albums, token).ConfigureAwait(false);
            if (release is null || track is null)
            {
                yield return new ItemFailed(EngineError.Unavailable, "bandcamp_missing") { SourceId = job.SourceId, Index = job.ItemIndex };
                continue;
            }

            if (track.Stream is not { } address)
            {
                yield return new ItemFailed(EngineError.PurchaseRequired, "bandcamp_purchase") { SourceId = track.Id, Index = job.ItemIndex };
                continue;
            }

            BandcampRelease? album = release;
            var albumId = track.AlbumId ?? release.AlbumId;
            if (release.Type == "t" && albumId is not null)
            {
                var key = (Band: release.BandId, Album: albumId);
                if (!albums.TryGetValue(key, out var fromAlbum))
                {
                    try { albums[key] = fromAlbum = await client.ReleaseAsync(key.Band, key.Album, "a", intent, token, reportHealth: false).ConfigureAwait(false); }
                    catch (Exception ex) when (Acquisition.Discography.DiscographyDownloads.IsSourceFailure(ex) || ex is OutboundWifiRequiredException)
                    {
                        // This second lookup is only for artwork. The selected track can still be transferred.
                        albums[key] = null;
                    }
                }
                album = fromAlbum;
            }

            var folder = job.StagingPath ?? YtDlpProtocol.TrackFolder(unit, stagingRoot, job);
            files.EnsureFolder(folder);
            var path = Path.Combine(folder, track.Id + ".fmp3-128.mp3");
            var updates = Channel.CreateUnbounded<EngineEvent>();
            using var transfer = CancellationTokenSource.CreateLinkedTokenSource(token);
            var work = TransferAsync(address, path, job, release, track, album, intent, unit.Upgrade, updates.Writer, transfer.Token);
            try
            {
                await foreach (var update in updates.Reader.ReadAllAsync(token).ConfigureAwait(false))
                    yield return update;
            }
            finally
            {
                await transfer.CancelAsync().ConfigureAwait(false);
                await work.ConfigureAwait(false);
            }
        }
    }

    private async Task TransferAsync(string address, string path, DownloadJob job, BandcampRelease release, BandcampTrack track, BandcampRelease? album,
        OutboundIntent intent, UpgradeTransfer? budget, ChannelWriter<EngineEvent> updates, CancellationToken token)
    {
        try
        {
            var offset = files.FileSize(path);
            using var response = await OpenAsync(address, offset, intent, token, CopyAsync).ConfigureAwait(false);
            if (response.StatusCode == HttpStatusCode.RequestedRangeNotSatisfiable)
            {
                if (offset > 0 && response.Content.Headers.ContentRange?.Length == offset)
                    ReportStarted(offset);
                else
                {
                    using (File.Create(path)) { }
                    throw new EngineFailedException(EngineError.ExpiredLink, "bandcamp_range");
                }
            }

            updates.TryWrite(new ItemFinished(path, "mp3-128") { SourceId = track.Id, Index = job.ItemIndex });
            updates.TryComplete();

            async Task CopyAsync(HttpResponseMessage reply, CancellationToken cancellationToken)
            {
                var range = reply.Content.Headers.ContentRange;
                if (reply.StatusCode == HttpStatusCode.PartialContent)
                {
                    if (range?.From != offset || range.To is not { } end || range.Length != end + 1)
                    {
                        if (offset > 0)
                            using (File.Create(path)) { }
                        throw new EngineFailedException(EngineError.ExpiredLink, "bandcamp_incomplete_range");
                    }
                }
                else if (reply.StatusCode == HttpStatusCode.OK)
                    offset = 0;
                else
                    throw new EngineFailedException(EngineError.Transient, "bandcamp_invalid_media_status");

                var size = reply.StatusCode == HttpStatusCode.OK ? reply.Content.Headers.ContentLength : range?.Length;
                ReportStarted(size);
                // The reader of the updates may be behind: nothing of the body is read before the budget allows it. The reader stops the
                // transfer once it sees the same report.
                if (budget is not null && size > budget.LargestFile)
                    await Task.Delay(Timeout.Infinite, cancellationToken).ConfigureAwait(false);
                await using var input = await reply.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
                await using var output = new FileStream(path, offset > 0 ? FileMode.Append : FileMode.Create,
                    FileAccess.Write, FileShare.None, 64 * 1024, FileOptions.Asynchronous);
                var buffer = new byte[64 * 1024];
                int read;
                while ((read = await ReadAsync(input, buffer, cancellationToken).ConfigureAwait(false)) > 0)
                {
                    await output.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
                    offset += read;
                    updates.TryWrite(new ItemProgress(offset, size, null, null) { SourceId = track.Id, Index = job.ItemIndex });
                    if (budget is not null && offset != size && (offset >= budget.LargestFile || !await budget.Budget.ObserveAsync().ConfigureAwait(false)))
                    {
                        // The part is whole on the disk before the transfer waits for its stop: the next night goes on from it.
                        await output.FlushAsync(cancellationToken).ConfigureAwait(false);
                        await Task.Delay(Timeout.Infinite, cancellationToken).ConfigureAwait(false);
                    }
                }
                if (size is { } expected && expected != offset)
                    throw new EngineFailedException(EngineError.Transient, "bandcamp_incomplete_body");
            }

            void ReportStarted(long? bytes) => updates.TryWrite(new ItemStarted("mp3-128", "mp3", bytes, track.DurationMs, "MP3 128")
            {
                SourceId = track.Id, Index = job.ItemIndex, Title = track.Title, Artist = track.Artist ?? release.Artist,
                Album = release.Album ?? (release.Type == "a" ? release.Title : null), Url = track.Url ?? release.Url,
                Artwork = new(SourceIds.Bandcamp, track.AlbumId ?? release.AlbumId ?? release.Id, album?.Artwork,
                    album?.Tracks.Count),
                Metadata = new(LinkType.Track, release.Artist, Year(release.Date), track.Number, "music_track", Container: "mp3",
                    Bitrate: 128, BandId: release.BandId, ReleaseId: track.AlbumId ?? (release.Type == "a" ? release.Id : null),
                    SourcePage: BandcampAddresses.HomePage(release.Url ?? track.Url)),
            });
        }
        catch (EngineFailedException ex) when (ex.Error == EngineError.RegionRestricted)
        {
            // A fact about this recording: the source works, and the others go on.
            updates.TryWrite(new ItemFailed(ex.Error, ex.Code) { SourceId = track.Id, Index = job.ItemIndex });
            updates.TryComplete();
        }
        catch (Exception ex)
        {
            updates.TryComplete(ex);
        }
    }

    private async Task<(BandcampRelease?, BandcampTrack?)> ResolveAsync(DownloadJob job, OutboundIntent intent,
        Dictionary<(string Band, string Album), BandcampRelease?> albums, CancellationToken token)
    {
        if (job.SourceId is not { } id || job.Link?.BandId is not { } band)
            return (null, null);
        try
        {
            BandcampRelease? release;
            if (job.Link.ReleaseId is { } album)
            {
                if (!albums.TryGetValue((band, album), out release))
                    albums[(band, album)] = release = await client.ReleaseAsync(band, album, "a", intent, token).ConfigureAwait(false);
            }
            else
                release = await client.ReleaseAsync(band, id, "t", intent, token).ConfigureAwait(false);
            return (release, release?.Tracks.FirstOrDefault(t => t.Id == id));
        }
        catch (SourceSearchException ex)
        {
            throw new EngineFailedException(ex.Failure switch
            {
                SourceFailure.Disabled => EngineError.SourceDisabled,
                SourceFailure.Broken => EngineError.ResponseBroken,
                SourceFailure.Blocked => EngineError.Blocked,
                _ => EngineError.Transient,
            }, "bandcamp_catalog");
        }
        catch (OutboundWifiRequiredException)
        {
            throw new EngineFailedException(EngineError.Transient, "wifi_required");
        }
    }

    private async Task<HttpResponseMessage> OpenAsync(string address, long offset, OutboundIntent intent, CancellationToken token,
        Func<HttpResponseMessage, CancellationToken, Task> consume)
    {
        try
        {
            var response = await client.OpenMediaAsync(address, offset, null, intent, token, consume).ConfigureAwait(false);
            var status = response.StatusCode;
            if (status is HttpStatusCode.OK or HttpStatusCode.PartialContent or HttpStatusCode.RequestedRangeNotSatisfiable)
                return response;
            response.Dispose();
            throw new EngineFailedException(status switch
            {
                HttpStatusCode.Forbidden or HttpStatusCode.Gone => EngineError.ExpiredLink,
                HttpStatusCode.NotFound => EngineError.Unavailable,
                HttpStatusCode.UnavailableForLegalReasons => EngineError.RegionRestricted,
                _ => EngineError.Transient,
            }, "bandcamp_http_" + (int)status);
        }
        catch (SourceSearchException ex)
        {
            throw new EngineFailedException(ex.Failure == SourceFailure.Disabled ? EngineError.SourceDisabled : EngineError.Transient,
                "bandcamp_connection");
        }
        catch (OutboundServiceDisabledException)
        {
            throw new EngineFailedException(EngineError.SourceDisabled, "service_disabled");
        }
        catch (OutboundBlockedException)
        {
            throw new EngineFailedException(EngineError.Blocked, "outbound_blocked");
        }
        catch (Exception ex) when (ex is HttpRequestException or OutboundWifiRequiredException ||
                                   ex is OperationCanceledException && !token.IsCancellationRequested)
        {
            throw new EngineFailedException(EngineError.Transient, "bandcamp_connection");
        }
    }

    private static async Task<int> ReadAsync(Stream input, Memory<byte> buffer, CancellationToken token)
    {
        using var idle = CancellationTokenSource.CreateLinkedTokenSource(token);
        idle.CancelAfter(TimeSpan.FromSeconds(30));
        try { return await input.ReadAsync(buffer, idle.Token).ConfigureAwait(false); }
        catch (Exception ex) when (ex is IOException or HttpRequestException ||
                                   ex is OperationCanceledException && !token.IsCancellationRequested)
        {
            throw new EngineFailedException(EngineError.Transient, "bandcamp_connection");
        }
    }

    private static int? Year(string? date) => date is { Length: >= 4 } && int.TryParse(date.AsSpan(0, 4), out var year) ? year : null;
}
