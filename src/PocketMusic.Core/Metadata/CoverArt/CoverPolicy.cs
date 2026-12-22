using Microsoft.Extensions.Logging;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Library.Import;
using PocketMusic.Core.Metadata.Outbound;
using PocketMusic.Core.Platform;

namespace PocketMusic.Core.Metadata.CoverArt;

/// <summary>
/// Counts active albums missing a cover or carrying a small app-managed cover.
/// </summary>
/// <param name="Missing">
/// The number of active albums without artwork.
/// </param>
/// <param name="Small">
/// The number of active albums with a small app-managed cover.
/// </param>
public sealed record CoverCounts(int Missing, int Small);

/// <summary>
/// Describes the cover information and actions available in the album details.
/// </summary>
/// <param name="OtherEdition">
/// Whether the displayed cover was selected from another edition.
/// </param>
/// <param name="CanUseOtherEdition">
/// Whether a cover from another edition is available for selection.
/// </param>
/// <param name="CanReplaceWithLarger">
/// Whether a larger matching cover is available for selection.
/// </param>
public sealed record AlbumCoverDetails(bool OtherEdition, bool CanUseOtherEdition, bool CanReplaceWithLarger)
{
    /// <summary>
    /// Whether there is cover information or an action to show.
    /// </summary>
    public bool HasContent => OtherEdition || CanUseOtherEdition || CanReplaceWithLarger;
}

/// <summary>
/// The result of an explicit cover change from the album details.
/// </summary>
public enum AlbumCoverActionResult
{
    /// <summary>
    /// The new cover was applied.
    /// </summary>
    Applied,
    /// <summary>
    /// No eligible replacement was found.
    /// </summary>
    NotFound,
    /// <summary>
    /// The required service is switched off.
    /// </summary>
    Disabled,
    /// <summary>
    /// An error prevented the cover from being fetched or saved.
    /// </summary>
    Unavailable,
}

internal enum CoverRefreshResult
{
    Done,
    Applied,
    Disabled,
    Unavailable,
}

/// <summary>
/// Refreshes artwork for enrichment, storage settings and library health.
/// </summary>
public sealed class CoverPolicy(LibraryDbWriter writer, CoverArtClient archive, AlbumCoverPublisher publisher,
    ExternalServices services, IPublishFileSystem files, ILogger<CoverPolicy> logger, YouTubeCoverSource? youtube = null, IStorageAccess? storage = null, DownloadCoverRepair? downloadRepair = null)
{
    /// <summary>
    /// Whether either artwork source is enabled.
    /// </summary>
    public bool Enabled => ArchiveEnabled || services.CoverFromSourcesEnabled;
    internal (bool Archive, bool Sources) EnabledSources => (ArchiveEnabled, services.CoverFromSourcesEnabled);
    private bool ArchiveEnabled => services.IsEnabled(OutboundProvider.CoverArtArchive);

    /// <summary>
    /// Counts albums by cover status.
    /// </summary>
    public async Task<CoverCounts> CountsAsync(CancellationToken token = default)
    {
        await ClassifyLegacyAsync(token).ConfigureAwait(false);
        return await writer.Database.ReadAsync(c => c.Query(
            $"""
            SELECT count(CASE WHEN {CoverAlbum.NeedsCover} THEN 1 END),
                   count(CASE WHEN o.app_managed=1 AND o.small=1 AND o.artwork_id=r.artwork_id THEN 1 END)
            FROM release r LEFT JOIN cover_origin o ON o.release_id=r.id
            WHERE EXISTS (SELECT 1 FROM track t WHERE t.release_id=r.id AND t.state='active')
            """, r => new CoverCounts(r.GetInt32(0), r.GetInt32(1))).Single(), token).ConfigureAwait(false);
    }

    /// <summary>
    /// Refreshes the selected albums, or every eligible album when no selection is supplied.
    /// </summary>
    public async Task RefreshAsync(IEnumerable<long>? albums = null, IProgress<(int Done, int Total)>? progress = null,
        CancellationToken token = default)
    {
        var sourceGrant = await StartSourceRefreshAsync(OutboundIntent.AfterImport, wifiOnly: false, token).ConfigureAwait(false);
        await writer.Ready.WaitAsync(token).ConfigureAwait(false);
        await PrepareRefreshAsync(token).ConfigureAwait(false);
        var ids = albums?.Distinct().ToList() ?? await RefreshableAsync(null, int.MaxValue, token).ConfigureAwait(false);

        progress?.Report((0, ids.Count));
        for (var i = 0; i < ids.Count; i++)
        {
            token.ThrowIfCancellationRequested();
            await RefreshWithGrantAsync(ids[i], OutboundIntent.AfterImport, sourceGrant, token, discoverOtherEdition: true).ConfigureAwait(false);
            progress?.Report((i + 1, ids.Count));
        }
    }

    internal Task<List<long>> RefreshableAsync(long? after, int count, CancellationToken token) =>
        writer.Database.ReadAsync(c => c.Query(
            $"""
            SELECT r.id FROM release r LEFT JOIN cover_origin o ON o.release_id=r.id
            WHERE r.id > coalesce(@after,0) AND ({CoverAlbum.NeedsCover} OR
                (o.artwork_id=r.artwork_id AND o.app_managed=1 AND
                    (o.small=1 OR (@repair=1 AND r.download_cover_repair=r.artwork_id))))
            AND EXISTS (SELECT 1 FROM track t WHERE t.release_id=r.id AND t.state='active')
            ORDER BY r.id LIMIT @count
            """, r => r.GetInt64(0), ("@after", after), ("@count", count), ("@repair", services.CoverFromSourcesEnabled)), token);

    internal Task<long?> ReleaseOfAsync(long track, CancellationToken token) =>
        writer.Database.ReadAsync(c => c.Scalar<long?>("SELECT release_id FROM track WHERE id=@id", ("@id", track)), token);

    internal async Task PrefetchEditionAsync(long release, string mbid, OutboundIntent intent, CancellationToken token)
    {
        if (ArchiveEnabled && await LoadAsync(release, token).ConfigureAwait(false) is { } album && CanRefresh(album))
            await archive.FindFrontAsync(mbid, false, intent, token, aboveSize: SizeFloor(album)).ConfigureAwait(false);
    }

    internal async Task<CoverRefreshResult> RefreshOneAsync(long releaseId, OutboundIntent intent, CancellationToken token, bool wifiOnly = false)
    {
        var sourceGrant = await StartSourceRefreshAsync(intent, wifiOnly, token).ConfigureAwait(false);
        return await RefreshWithGrantAsync(releaseId, intent, sourceGrant, token).ConfigureAwait(false);
    }

    internal Task<OutboundIntent?> StartSourceRefreshAsync(OutboundIntent intent, bool wifiOnly, CancellationToken token) =>
        youtube is null ? Task.FromResult<OutboundIntent?>(null) : services.StartCoverRequestAsync(wifiOnly, token, intent.MayDispatch);

    internal async Task<CoverRefreshResult> RefreshWithGrantAsync(long releaseId, OutboundIntent intent, OutboundIntent? sourceGrant,
        CancellationToken token, bool discoverOtherEdition = false)
    {
        try
        {
            var album = await LoadAsync(releaseId, token).ConfigureAwait(false);
            if (album is null)
                return CoverRefreshResult.Done;
            var archiveEnabled = ArchiveEnabled;
            var archiveIntent = archiveEnabled ? intent : null;
            if (downloadRepair is not null &&
                await downloadRepair.TryRefreshAsync(album, sourceGrant?.ForCoverAlbum(), archiveIntent, token).ConfigureAwait(false))
                return CoverRefreshResult.Done;
            if (album.Managed && album.Provider == "ytmusic" && youtube is not null)
                await youtube.ReleaseCompletedDownloadsAsync(releaseId).ConfigureAwait(false);
            if (!CanRefresh(album))
                return CoverRefreshResult.Done;

            var group = album.Mbid is null;
            var id = group ? album.Group : album.Mbid;
            if (id is not null && archiveEnabled &&
                await archive.FindFrontAsync(id, group, intent, token, aboveSize: SizeFloor(album), accept: candidate =>
                    candidate.Image.Side > album.Side && (album.ReplacedArtworkId is null ||
                        CoverImageFacts.Similar(album.PerceptualHash, candidate.Image.PerceptualHash))).ConfigureAwait(false) is { } caa)
            {
                return await publisher.PublishManagedAsync(releaseId, caa, album.Sha256, token).ConfigureAwait(false)
                    ? CoverRefreshResult.Applied : CoverRefreshResult.Done;
            }

            if (album.Sha256 is null && youtube is not null)
            {
                using var selection = await youtube.FindAsync(album, sourceGrant?.ForCoverAlbum(), token).ConfigureAwait(false);
                if (selection is not null)
                {
                    if (await publisher.PublishManagedAsync(releaseId, selection.Source, null, token, grant: selection.Grant).ConfigureAwait(false))
                    {
                        await youtube.ReleaseCompletedDownloadsAsync(releaseId).ConfigureAwait(false);
                        return CoverRefreshResult.Applied;
                    }
                    return CoverRefreshResult.Done;
                }
            }

            if (album.Sha256 is null && downloadRepair is not null &&
                await downloadRepair.TryRefreshAsync(album, sourceGrant?.ForCoverAlbum(), archiveIntent, token, afterSourceSearch: true).ConfigureAwait(false))
                return CoverRefreshResult.Done;

            if (discoverOtherEdition && archiveEnabled && album.Sha256 is null && album.Mbid is not null && album.Group is { } groupId)
                await archive.FindFrontAsync(groupId, true, intent, token).ConfigureAwait(false);

            return !archiveEnabled && (id is not null || sourceGrant is null || sourceGrant.OwnerCancellation.IsCancellationRequested)
                ? CoverRefreshResult.Disabled : CoverRefreshResult.Done;
        }
        catch (OutboundServiceDisabledException)
        {
            return CoverRefreshResult.Disabled;
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            return CoverRefreshResult.Disabled;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or MetadataUnavailableException or OutboundBlockedException or OutboundWifiRequiredException)
        {
            logger.LogInformation("The cover for album {AlbumId} could not be refreshed ({ErrorType}).", releaseId, ex.GetType().Name);
            return CoverRefreshResult.Unavailable;
        }
    }

    /// <summary>
    /// Reads the attribution and the actions available from locally known artwork.
    /// </summary>
    public async Task<AlbumCoverDetails> DetailsAsync(long releaseId, CancellationToken token = default)
    {
        var album = await LoadAsync(releaseId, token).ConfigureAwait(false);
        if (album is null)
            return new(false, false, false);
        using var larger = await LargerCachedCoverAsync(album, token).ConfigureAwait(false);
        var otherEdition = album.Sha256 is null && album.Mbid is not null && album.Group is { } group && ArchiveEnabled &&
            await archive.FindFrontAsync(group, true, OutboundIntent.AfterImport, token, cachedOnly: true).ConfigureAwait(false) is not null;
        return new(album.Managed && album.Provider == "caa-group", otherEdition, larger is not null);
    }

    /// <summary>
    /// Applies a cover from another edition at the owner's request.
    /// </summary>
    public async Task<AlbumCoverActionResult> UseOtherEditionAsync(long releaseId, CancellationToken token = default)
    {
        if (!ArchiveEnabled)
            return AlbumCoverActionResult.Disabled;
        try
        {
            if (await LoadAsync(releaseId, token).ConfigureAwait(false) is not { Sha256: null, Mbid: not null, Group: { } group } album ||
                !CanRefresh(album) ||
                await archive.FindFrontAsync(group, true, OutboundIntent.AfterImport, token, cachedOnly: true).ConfigureAwait(false) is not { } cover)
                return AlbumCoverActionResult.NotFound;

            return await publisher.PublishManagedAsync(releaseId, cover, null, token).ConfigureAwait(false)
                ? AlbumCoverActionResult.Applied : AlbumCoverActionResult.NotFound;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.LogInformation("The cover from another edition for album {AlbumId} was unavailable.", releaseId);
            return AlbumCoverActionResult.Unavailable;
        }
    }

    /// <summary>
    /// Replaces the displayed cover with a larger verified match at the owner's request.
    /// </summary>
    public async Task<AlbumCoverActionResult> ReplaceWithLargerAsync(long releaseId, CancellationToken token = default)
    {
        if (await LoadAsync(releaseId, token).ConfigureAwait(false) is not { } album)
            return AlbumCoverActionResult.NotFound;
        using var larger = await LargerCachedCoverAsync(album, token).ConfigureAwait(false);
        if (larger is null)
            return AlbumCoverActionResult.NotFound;
        var source = await LargestMatchingArchiveCoverAsync(larger.Source, token).ConfigureAwait(false);
        if (!await publisher.PublishManagedAsync(releaseId, source, album.Sha256, token, confirmedReplacement: true).ConfigureAwait(false))
            return AlbumCoverActionResult.NotFound;
        if (youtube is not null)
            await youtube.ReleaseCompletedDownloadsAsync(releaseId).ConfigureAwait(false);
        return AlbumCoverActionResult.Applied;
    }

    private async Task<CoverSource> LargestMatchingArchiveCoverAsync(CoverSource cached, CancellationToken token)
    {
        if (!ArchiveEnabled || cached.Provider is not ("caa" or "caa-group") || cached.Image.Side >= 1200)
            return cached;
        try
        {
            return await archive.FindFrontAsync(cached.Reference, cached.Provider == "caa-group", OutboundIntent.ArtistDiscography, token,
                aboveSize: cached.RequestedSize ?? cached.Image.Side, accept: candidate => candidate.Image.Side > cached.Image.Side &&
                    CoverImageFacts.Similar(candidate.Image.PerceptualHash, cached.Image.PerceptualHash)).ConfigureAwait(false) ?? cached;
        }
        catch (Exception ex) when (ex is MetadataUnavailableException or OutboundServiceDisabledException or OutboundBlockedException)
        {
            logger.LogDebug("The archive could not provide a larger version of the cached cover ({ErrorType}).", ex.GetType().Name);
            return cached;
        }
    }

    private async Task<CoverSelection?> LargerCachedCoverAsync(CoverAlbum album, CancellationToken token)
    {
        if (album.Sha256 is null || album.Managed || album.SourcePath is null)
            return null;
        try
        {
            CoverImageFacts? current = null;
            if ((album.Mbid ?? album.Group) is { } id &&
                await archive.FindFrontAsync(id, album.Mbid is null, OutboundIntent.AfterImport, token,
                    cachedOnly: true, aboveSize: album.Side, accept: candidate => MatchesLarger(candidate.Image))
                    .ConfigureAwait(false) is { } archiveCover)
                return new(archiveCover);

            var cached = youtube is null ? null : await youtube.FindCachedAsync(album, token).ConfigureAwait(false);
            try
            {
                if (cached is not null && MatchesLarger(cached.Source.Image))
                {
                    var match = cached;
                    cached = null;
                    return match;
                }
                return null;
            }
            finally
            {
                cached?.Dispose();
            }

            bool MatchesLarger(CoverImageFacts candidate)
            {
                if (candidate.Side <= album.Side)
                    return false;
                current ??= publisher.ReadCurrentImage(album.SourcePath, album.SourceKind!, album.Sha256);
                return current is not null && current.Sha256 == album.Sha256 && candidate.Side > current.Side &&
                    CoverImageFacts.Similar(current.PerceptualHash, candidate.PerceptualHash);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.LogDebug("The current artwork for album {AlbumId} could not be compared.", album.Id);
            return null;
        }
    }

    internal async Task PrepareRefreshAsync(CancellationToken token)
    {
        youtube?.ClearAbandonedDownloads();
        await ClassifyLegacyAsync(token).ConfigureAwait(false);
        await publisher.RecoverCopiesAsync(token).ConfigureAwait(false);
        if (storage is not ({ HasCollectionAccess: false } or { IsMounted: false }))
        {
            await publisher.ReconcileFolderCoversAsync(null, token).ConfigureAwait(false);
            if (downloadRepair is not null)
                await downloadRepair.PrepareAsync(token).ConfigureAwait(false);
        }
    }

    internal async Task ClassifyLegacyAsync(CancellationToken token)
    {
        await writer.Ready.WaitAsync(token).ConfigureAwait(false);
        if (storage is { HasCollectionAccess: false } or { IsMounted: false })
            return;

        var candidates = await writer.Database.ReadAsync(c => c.Query(
            """
            SELECT r.id, r.mbid, a.source_path, o.sha256, a.id
            FROM cover_origin o JOIN release r ON r.id=o.release_id JOIN artwork a ON a.id=o.artwork_id
            WHERE o.provider='folder' AND o.app_managed=0 AND o.requested_size IS NULL AND r.mbid IS NOT NULL AND r.artwork_id=a.id
            """, r => (Id: r.GetInt64(0), Mbid: r.GetString(1), Path: r.GetString(2), Sha: r.GetString(3), Artwork: r.GetInt64(4))), token).ConfigureAwait(false);
        foreach (var row in candidates)
        {
            token.ThrowIfCancellationRequested();
            try
            {
                // In 0.3.0 the positive front cache was the private <MBID> file. A folder cover
                // also had to be at the exact name written by the old publisher.
                if (Path.GetFileName(row.Path) is "cover.jpg" or "cover.png" &&
                    archive.LegacyReleaseCover(row.Mbid) is { } cached &&
                    files.FileExists(row.Path) && files.ComputeSha256(row.Path) == row.Sha &&
                    archive.Read(cached, 1, requireSquare: false) is { } facts && facts.Sha256 == row.Sha)
                {
                    await publisher.ClassifyLegacyCoverAsync(row.Id, row.Artwork, row.Mbid, row.Path, cached, facts, token)
                        .ConfigureAwait(false);
                    continue;
                }

                await writer.ExecuteAsync(c => c.Execute(
                    """
                    UPDATE cover_origin SET requested_size=0 WHERE release_id=@id AND artwork_id=@art
                        AND sha256=@sha AND app_managed=0 AND requested_size IS NULL
                    """, ("@id", row.Id), ("@art", row.Artwork), ("@sha", row.Sha)), token).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                logger.LogDebug("Legacy cover for album {AlbumId} could not be verified.", row.Id);
            }
        }
    }

    private Task<CoverAlbum?> LoadAsync(long releaseId, CancellationToken token) =>
        writer.Database.ReadAsync(c => CoverAlbum.Read(c, releaseId), token);

    private bool CanRefresh(CoverAlbum album) => album.Tracks.Count > 0 &&
        (album.Sha256 is null || album.Managed && album.Small &&
            (album.Provider != "caa-group" || album.Mbid is null) && album.Tracks.All(t => !t.Embedded)) &&
        !publisher.HasForeignFolderCover(album);

    private static int SizeFloor(CoverAlbum album) => album.Sha256 is null ? 0 : Math.Min(album.RequestedSize ?? album.Side, album.Side);
}
