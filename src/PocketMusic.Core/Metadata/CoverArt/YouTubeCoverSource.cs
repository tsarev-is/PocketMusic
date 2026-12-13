using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;
using PocketMusic.Core.Acquisition.Discography;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Library.Import;
using PocketMusic.Core.Metadata.Outbound;
using PocketMusic.Core.Platform;
using PocketMusic.Core.Sources;
using PocketMusic.Core.Sources.YouTube;
using PocketMusic.Core.Text;

namespace PocketMusic.Core.Metadata.CoverArt;

internal sealed record DownloadCoverReference(string AlbumId, string? Url, IReadOnlyList<AlbumCopyTrack> Tracks,
    byte[]? Bytes = null, int? RequestedSize = null);

internal sealed record CoverSelection(CoverSource Source, OutboundIntent? Grant = null, Action? Cleanup = null)
    : IDisposable
{
    public void Dispose() => Cleanup?.Invoke();
}

/// <summary>
/// Carries album artwork from an explicit download and finds artwork for albums the archive could not cover.
/// </summary>
public sealed partial class YouTubeCoverSource(LibraryDbWriter writer, CoverArtClient cache,
    YouTubeMusicSearch search, YouTubeAlbums albums, YouTubeArtwork searchImages, IPublishFileSystem files,
    IAppDirectories directories, ILogger<YouTubeCoverSource> logger)
{
    private readonly SemaphoreSlim[] _lookups = Enumerable.Range(0, 16).Select(_ => new SemaphoreSlim(1, 1)).ToArray();
    private readonly Lock _staging = new();
    private bool _clearedStaging;

    private string StagingDirectory => Path.Combine(directories.WorkDirectory, "cover-downloads");

    internal void ClearAbandonedDownloads()
    {
        lock (_staging)
        {
            if (_clearedStaging)
                return;
            if (files.DirectoryExists(StagingDirectory))
                foreach (var item in files.List(StagingDirectory).Where(e => !e.IsDirectory && e.Path.EndsWith(".part", StringComparison.Ordinal)))
                    files.Delete(item.Path);
            _clearedStaging = true;
        }
    }

    internal DownloadCoverReference Capture(DownloadCoverReference reference, string? searchUrl)
    {
        byte[]? best = null;
        int? size = null;
        foreach (var url in new[] { searchUrl, reference.Url }.OfType<string>().Distinct().Where(IsAlbumArtUrl))
        {
            Consider(searchImages.CachedAlbumImage(url), RequestedSize(url));
            if (cache.CachedOpenedAlbumArt(reference.AlbumId, url) is { } path &&
                files.GetStamp(path) is { Size: <= AlbumCoverPublisher.MaxCoverBytes })
            {
                try { Consider(files.ReadBytes(path), RequestedSize(url)); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    logger.LogDebug("The cached picture was unavailable when the download was queued.");
                }
            }
        }

        return reference with { Bytes = best, RequestedSize = size };

        void Consider(byte[]? bytes, int? requested)
        {
            if (bytes is null || Library.Tags.ImageProbe.TryRead(bytes) is not { } image)
                return;
            var old = best is null ? null : Library.Tags.ImageProbe.TryRead(best);
            if (old is not null && Math.Min(old.Width, old.Height) >= Math.Min(image.Width, image.Height))
                return;
            best = bytes;
            size = requested;
        }
    }

    internal async Task<CoverSelection?> FindAsync(CoverAlbum album, OutboundIntent? intent, CancellationToken token)
    {
        var job = await FindDownloadAsync(album, token).ConfigureAwait(false);
        if (job is { Bytes: { } bytes } && CoverImageFacts.Read(bytes, 600) is { } pinned)
            return FromDownload(album.Id, job, bytes, pinned);

        if (intent is null || intent.OwnerCancellation.IsCancellationRequested)
            return null;

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, intent.OwnerCancellation);
        if (job is not null || album.Provider == "ytmusic")
        {
            var knownKey = FormattableString.Invariant($"release:{album.Id}:{job?.AlbumId ?? album.Reference}");
            return await cache.IsYouTubeLookupMissingAsync(knownKey, linked.Token).ConfigureAwait(false) ? null :
                await FindOnNetworkAsync(album, job, intent, knownKey, linked.Token).ConfigureAwait(false);
        }

        // A changed track list can turn a previous miss into a match. Keep the identity local.
        var trackList = album.Tracks.DistinctBy(track => track.Id)
            .Select(track => new { Title = NameNormalizer.Normalize(track.Title), track.Duration });
        var identity = new[] { NameNormalizer.Normalize(album.Artist), NameNormalizer.Normalize(album.Title) }
            .Concat(trackList.Select(track => FormattableString.Invariant($"{track.Duration}:{track.Title}")));
        var key = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(string.Concat(
            identity.Select(part => FormattableString.Invariant($"{part.Length}:{part}"))))));
        var slot = _lookups[(uint)StringComparer.Ordinal.GetHashCode(key) % _lookups.Length];
        await slot.WaitAsync(linked.Token).ConfigureAwait(false);
        try
        {
            return await cache.IsYouTubeLookupMissingAsync(key, linked.Token).ConfigureAwait(false) ? null :
                await FindOnNetworkAsync(album, null, intent, key, linked.Token).ConfigureAwait(false);
        }
        finally
        {
            slot.Release();
        }
    }

    private async Task<CoverSelection?> FindOnNetworkAsync(CoverAlbum album, DownloadCoverReference? job,
        OutboundIntent intent, string? lookupKey, CancellationToken token)
    {
        try
        {
            if (job is { } source)
            {
                var response = await FindForDownloadAsync(source, intent, token).ConfigureAwait(false);
                if (response is null && lookupKey is not null)
                    await cache.RememberMissingYouTubeLookupAsync(lookupKey, token).ConfigureAwait(false);
                return response is null ? null : new(response with { VerifiedReleaseId = album.Id }, intent);
            }

            // Only the artist and album title are sent. The comparison with the collection happens locally.
            if (album.Provider == "ytmusic" && album.Reference is { } id && IsAlbumId(id))
            {
                var known = await albums.ReadAsync(id, intent, token).ConfigureAwait(false);
                var restored = known is not null && Matches(album, known)
                    ? await FetchAsync(id, known.CoverUrl, intent, token).ConfigureAwait(false) : null;
                if (restored is null && lookupKey is not null)
                    await cache.RememberMissingYouTubeLookupAsync(lookupKey, token).ConfigureAwait(false);
                return restored is null ? null : new(restored with { VerifiedReleaseId = album.Id }, intent);
            }

            var results = await search.FindAlbumsAsync(album.Artist + " " + album.Title, intent, token).ConfigureAwait(false);
            var candidates = results.Where(r => IsAlbumId(r.Id) && Same(r.Title, album.Title) &&
                r.Artists.Any(a => Same(a, album.Artist))).DistinctBy(r => r.Id).Take(5);
            (RawResult Result, AlbumEdition Edition)? match = null;
            var incomplete = false;
            foreach (var result in candidates)
            {
                var edition = await albums.ReadAsync(result.Id, intent, token).ConfigureAwait(false);
                if (edition is null)
                {
                    incomplete = true;
                    continue;
                }
                if (!Matches(album, edition))
                    continue;
                if (match is not null)
                {
                    if (lookupKey is not null)
                        await cache.RememberMissingYouTubeLookupAsync(lookupKey, token).ConfigureAwait(false);
                    return null;
                }
                match = (result, edition);
            }

            var image = match is { } found
                ? await FetchAsync(found.Result.Id, found.Edition.CoverUrl ?? found.Result.ThumbnailUrl, intent, token).ConfigureAwait(false)
                : null;
            if (image is null && lookupKey is not null && !incomplete)
                await cache.RememberMissingYouTubeLookupAsync(lookupKey, token).ConfigureAwait(false);
            return image is null ? null : new(image with { VerifiedReleaseId = album.Id }, intent);
        }
        catch (Exception ex) when (ex is SourceSearchException or OutboundServiceDisabledException)
        {
            logger.LogDebug("The source could not provide an album cover ({ErrorType}).", ex.GetType().Name);
            return null;
        }
    }

    internal async Task<CoverSelection?> FindCachedAsync(CoverAlbum album, CancellationToken token)
    {
        var job = await FindDownloadAsync(album, token).ConfigureAwait(false);
        if (job is not { } saved)
            return null;
        if (saved.Bytes is { } bytes && CoverImageFacts.Read(bytes, 600) is { } pinned)
            return FromDownload(album.Id, saved, bytes, pinned);
        var cached = AlbumImageAddress(saved.Url) is { } address
            ? await cache.GetCachedYouTubeAsync(saved.AlbumId, address, token).ConfigureAwait(false) : null;
        return cached is null ? null : new(cached with { VerifiedReleaseId = album.Id });
    }

    private async Task<CoverSource?> FindForDownloadAsync(DownloadCoverReference reference, OutboundIntent intent, CancellationToken token)
    {
        if (reference.Url is { } url && IsAlbumArtUrl(url))
            return await FetchAsync(reference.AlbumId, url, intent, token).ConfigureAwait(false);

        var page = await albums.ReadAsync(reference.AlbumId, intent, token).ConfigureAwait(false);
        if (page is null || !reference.Tracks.All(t => page.Tracks.Any(p => p.VideoId == t.Id ||
            SameTrack(t.Title, t.DurationMs, p.Title, p.DurationMs))))
            return null;
        return await FetchAsync(reference.AlbumId, page.CoverUrl, intent, token).ConfigureAwait(false);
    }

    private Task<CoverSource?> FetchAsync(string id, string? url, OutboundIntent intent, CancellationToken token) =>
        AlbumImageAddress(url) is { } address ? cache.GetYouTubeAsync(id, address, intent, token) : Task.FromResult<CoverSource?>(null);

    private static Uri? AlbumImageAddress(string? url) =>
        IsAlbumArtUrl(url) && Uri.TryCreate(Dimensions().Replace(url!, "=w1200-h1200", 1), UriKind.Absolute, out var address)
            ? address : null;

    private Task<DownloadCoverReference?> FindDownloadAsync(CoverAlbum album, CancellationToken token) =>
        writer.Database.ReadAsync<DownloadCoverReference?>(c =>
        {
            var rows = c.Query(
                """
                SELECT DISTINCT dc.job_id, dc.album_id, dc.url, dc.tracks, dc.bytes, dc.requested_size,
                    CASE WHEN parent.kind='track' THEN parent.album ELSE parent.title END,
                    CASE WHEN parent.kind='track' THEN json_extract(parent.discography_json,'$.edition.artist') ELSE parent.artist END
                FROM download_cover dc JOIN download_job parent ON parent.id=dc.job_id
                JOIN download_job child ON child.parent_id=dc.job_id OR (parent.kind='track' AND child.id=dc.job_id)
                JOIN track t ON t.id=child.track_id
                WHERE child.state='imported' AND child.superseded=0 AND t.release_id=@release
                ORDER BY dc.job_id DESC
                """, r => (Id: r.GetInt64(0), AlbumId: r.GetString(1), Url: r.GetStringOrNull(2), Tracks: r.GetString(3),
                    Bytes: r.IsDBNull(4) ? null : (byte[])r.GetValue(4), Size: r.GetInt32OrNull(5),
                    Title: r.GetString(6), Artist: r.GetStringOrNull(7)), ("@release", album.Id));
            foreach (var row in rows.Where(row => IsAlbumId(row.AlbumId) && Same(row.Title, album.Title) && Same(row.Artist, album.Artist)))
            {
                var tracks = JsonSerializer.Deserialize(row.Tracks, DiscographyJson.Default.IReadOnlyListAlbumCopyTrack) ?? [];
                var matchingChildren = c.Query(
                    """
                    SELECT child.track_id, child.source_id FROM download_job child JOIN track t ON t.id=child.track_id
                    WHERE (child.parent_id=@job OR child.id=@job) AND child.kind='track' AND t.release_id=@release AND child.state='imported' AND child.superseded=0
                    """, r => (Track: r.GetInt64(0), Video: r.GetStringOrNull(1)), ("@job", row.Id), ("@release", album.Id));
                if (!matchingChildren.Any(child => album.Tracks.Any(local => local.Id == child.Track &&
                    tracks.Any(t => t.Id == child.Video && SameTrack(t.Title, t.DurationMs, local.Title, local.Duration)))))
                    continue;
                // A download can be partially complete. Its verified track mapping is the link to the source edition.
                return new(row.AlbumId, row.Url, tracks, row.Bytes, row.Size);
            }

            return null;
        }, token);

    internal Task ReleaseCompletedDownloadsAsync(long releaseId) => writer.ExecuteAsync(c => c.Execute(
        """
        UPDATE download_cover SET bytes=NULL
        WHERE bytes IS NOT NULL AND EXISTS (
            SELECT 1 FROM download_job parent JOIN download_job child ON child.parent_id=parent.id OR (parent.kind='track' AND child.id=parent.id)
            JOIN track t ON t.id=child.track_id JOIN cover_origin o ON o.release_id=t.release_id
            WHERE parent.id=download_cover.job_id AND parent.state='imported' AND child.state='imported'
                AND t.release_id=@release AND o.app_managed=1 AND o.provider='ytmusic' AND o.ref=download_cover.album_id
        )
        """, ("@release", releaseId)));

    private CoverSelection FromDownload(long releaseId, DownloadCoverReference reference, byte[] bytes, CoverImageFacts image)
    {
        ClearAbandonedDownloads();
        files.CreateDirectory(StagingDirectory);
        var path = Path.Combine(StagingDirectory, Guid.NewGuid().ToString("N") + image.Extension + ".part");
        try
        {
            using var stream = files.OpenWrite(path);
            stream.Write(bytes);
            return new(new CoverSource("ytmusic", reference.AlbumId, reference.RequestedSize, path, image)
                { VerifiedReleaseId = releaseId }, Cleanup: () => files.Delete(path));
        }
        catch
        {
            files.Delete(path);
            throw;
        }
    }

    private static bool Matches(CoverAlbum local, AlbumEdition remote)
    {
        var tracks = local.Tracks.DistinctBy(t => t.Id).ToList();
        return tracks.Count > 0 && tracks.Count == remote.Tracks.Count && Same(local.Title, remote.Title) &&
            (remote.Artist is null || Same(local.Artist, remote.Artist)) &&
            tracks.Zip(remote.Tracks).All(pair => !string.IsNullOrWhiteSpace(pair.Second.VideoId) &&
                SameTrack(pair.First.Title, pair.First.Duration, pair.Second.Title, pair.Second.DurationMs));
    }

    private static bool SameTrack(string title, long? duration, string? otherTitle, long? otherDuration) =>
        Same(title, otherTitle) && (duration is null || otherDuration is null || DiscographyMatching.DurationMatches(duration, otherDuration));

    private static bool Same(string? first, string? second) =>
        !string.IsNullOrWhiteSpace(first) && !string.IsNullOrWhiteSpace(second) &&
        NameNormalizer.Normalize(first) == NameNormalizer.Normalize(second);

    internal static bool IsAlbumId(string id) =>
        (id.StartsWith("MPREb_", StringComparison.Ordinal) || id.StartsWith("OLAK5uy", StringComparison.Ordinal)) &&
        id.All(ch => char.IsAsciiLetterOrDigit(ch) || ch is '_' or '-');

    private static bool IsAlbumArtUrl(string? url) => Uri.TryCreate(url, UriKind.Absolute, out var address) &&
        OutboundRegistry.IsCoverImage(address);

    internal static int? RequestedSize(string url) =>
        int.TryParse(Dimensions().Match(url).Groups[1].Value, out var size) ? size : null;

    [GeneratedRegex(@"=w(\d+)-h\d+")]
    private static partial Regex Dimensions();
}
