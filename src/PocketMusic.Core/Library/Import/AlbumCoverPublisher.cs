using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;
using PocketMusic.Core.Library.Artwork;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Library.Indexing;
using PocketMusic.Core.Library.Tags;
using PocketMusic.Core.Platform;
using PocketMusic.Core.Metadata.CoverArt;
using PocketMusic.Core.Metadata.Outbound;

namespace PocketMusic.Core.Library.Import;

/// <summary>
/// An image that came out of an archive.
/// </summary>
/// <param name="Name">
/// Its name in the archive (for the choice of the cover).
/// </param>
/// <param name="Path">
/// The unpacked file in staging.
/// </param>
/// <param name="Size">
/// Size in bytes.
/// </param>
public sealed record CoverCandidate(string Name, string Path, long Size);

/// <summary>
/// Publishes verified album artwork to private storage, with a copy alongside the album when the folder can accept it.
/// </summary>
public sealed class AlbumCoverPublisher
{
    private static readonly string[] CoverNames = ["cover", "folder", "front"];
    private static readonly TimeSpan AssetGracePeriod = TimeSpan.FromMinutes(10);
    private static readonly string[] CoverExtensions = [".jpg", ".jpeg", ".png", ".webp"];

    /// <summary>
    /// The largest cover file that is taken.
    /// </summary>
    public const long MaxCoverBytes = 16L * 1024 * 1024;

    /// <summary>
    /// The largest cover in pixels that is taken (the thumbnail renderer decodes the whole picture).
    /// </summary>
    public const long MaxCoverPixels = 50_000_000;

    private readonly LibraryDbWriter _writer;
    private readonly IPublishFileSystem _files;
    private readonly IThumbnailQueue _thumbnails;
    private readonly LibraryEvents _events;
    private readonly ILogger<AlbumCoverPublisher> _logger;
    private readonly string _coverDirectory;
    private readonly TagReader? _tags;
    private readonly SemaphoreSlim _publication = new(1, 1);

    /// <summary>
    /// Creates the publisher.
    /// </summary>
    /// <param name="writer">
    /// The single writer of the library database.
    /// </param>
    /// <param name="files">
    /// File operations.
    /// </param>
    /// <param name="thumbnails">
    /// Queue of cover thumbnails.
    /// </param>
    /// <param name="events">
    /// Library change events.
    /// </param>
    /// <param name="logger">
    /// Log.
    /// </param>
    public AlbumCoverPublisher(
        LibraryDbWriter writer,
        IPublishFileSystem files,
        IThumbnailQueue thumbnails,
        LibraryEvents events,
        ILogger<AlbumCoverPublisher> logger, IAppDirectories? directories = null, TagReader? tags = null)
    {
        _writer = writer;
        _files = files;
        _thumbnails = thumbnails;
        _events = events;
        _logger = logger;
        _tags = tags;
        _coverDirectory = Path.Combine(Path.GetDirectoryName(directories?.DatabaseDirectory ?? writer.Database.Path)!, "cover-assets");
    }

    /// <summary>
    /// The image the archive means as its cover: a name <c>cover</c>, <c>folder</c> or <c>front</c> (any case), otherwise the largest.
    /// </summary>
    /// <param name="candidates">
    /// The images of the archive.
    /// </param>
    /// <returns>
    /// The chosen image, or <see langword="null"/> when there are none.
    /// </returns>
    public static CoverCandidate? Choose(IReadOnlyList<CoverCandidate> candidates)
    {
        var named = candidates
            .Where(c => CoverNames.Contains(Path.GetFileNameWithoutExtension(c.Name), StringComparer.OrdinalIgnoreCase))
            .OrderBy(c => Array.FindIndex(CoverNames, n => n.Equals(Path.GetFileNameWithoutExtension(c.Name), StringComparison.OrdinalIgnoreCase)))
            .ThenByDescending(c => c.Size)
            .FirstOrDefault();
        return named ?? candidates.OrderByDescending(c => c.Size).FirstOrDefault();
    }

    /// <summary>
    /// Publishes the cover next to the tracks of the archive when they have none of their own.
    /// </summary>
    /// <param name="candidates">
    /// The images of the archive.
    /// </param>
    /// <param name="trackIds">
    /// The tracks that were imported from the archive.
    /// </param>
    /// <param name="cancellationToken">
    /// Stops the work.
    /// </param>
    /// <returns>
    /// The number of folders that got the cover.
    /// </returns>
    public async Task<int> PublishAsync(IReadOnlyList<CoverCandidate> candidates, IReadOnlyList<long> trackIds, CancellationToken cancellationToken = default)
    {
        if (Choose(candidates) is not { } cover || trackIds.Count == 0)
            return 0;

        ImageInfo? image;
        string hash;
        try
        {
            using var stream = _files.OpenRead(cover.Path);
            if (stream.Length > MaxCoverBytes)
                return 0;
            var header = new byte[(int)Math.Min(stream.Length, 256 * 1024)];
            await stream.ReadExactlyAsync(header, cancellationToken).ConfigureAwait(false);
            image = ImageProbe.TryRead(header);
            if (image is null || (long)image.Width * image.Height > MaxCoverPixels)
                return 0;
            hash = _files.ComputeSha256(cover.Path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(ex, "The owner's imported cover could not be read.");
            return 0;
        }

        var (list, parameters) = Sql.InList(trackIds, "t");
        var paths = await _writer.Database.ReadAsync(c => c.Query(
            "SELECT f.path, f.artwork_id FROM track_file tf JOIN file f ON f.id=tf.file_id " +
            $"WHERE tf.track_id IN {list} AND f.publish_state='published'",
            r => (Path: r.GetString(0), Embedded: !r.IsDBNull(1)), parameters), cancellationToken).ConfigureAwait(false);
        var folders = paths.GroupBy(row => Path.GetDirectoryName(row.Path), StringComparer.Ordinal)
            .Where(folder => !string.IsNullOrEmpty(folder.Key) && folder.All(row => !row.Embedded));
        var extension = image.Mime switch { "image/png" => ".png", "image/webp" => ".webp", _ => ".jpg" };

        await _publication.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var count = 0;
            foreach (var group in folders)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var folder = group.Key!;
                var existing = FolderCovers(folder);
                var target = Path.Combine(folder, "cover" + extension);
                if (existing.Count == 0)
                    CopyToFolder(cover.Path, target, hash, null, cancellationToken);
                else if (existing.Count == 1 && HasHash(existing[0], hash))
                    target = existing[0];
                else
                    continue;

                var facts = new ArtworkFacts(hash, image.Mime, image.Width, image.Height);
                var tracks = await _writer.ExecuteAsync(c => LibraryIndexer.AttachFolderArtwork(c, folder, new FolderArtwork(target, facts)))
                    .ConfigureAwait(false);
                _events.Raise(new LibraryChange(tracks, LibraryChangeKind.Updated));
                _thumbnails.Enqueue([hash]);
                count++;
            }
            return count;
        }
        finally
        {
            _publication.Release();
        }
    }

    /// <summary>
    /// Imports artwork from an archive whose Bandcamp origin was verified during import.
    /// </summary>
    public async Task<int> PublishBandcampAsync(IReadOnlyList<CoverCandidate> candidates, IReadOnlyList<long> trackIds,
        CancellationToken token = default)
    {
        if (trackIds.Count == 0 || candidates.Count == 0)
            return 0;
        var (list, parameters) = Sql.InList(trackIds, "t");
        var releases = await _writer.Database.ReadAsync(c => c.Query(
            $"SELECT DISTINCT release_id FROM track WHERE id IN {list} AND state='active'",
            r => r.GetInt64OrNull(0), parameters), token).ConfigureAwait(false);
        if (releases is not [{ } release])
            return 0;

        var usable = new List<(CoverCandidate Candidate, CoverImageFacts Facts)>();
        foreach (var candidate in candidates)
        {
            token.ThrowIfCancellationRequested();
            if (candidate.Size <= MaxCoverBytes && ReadImage(candidate.Path, 600) is { } image)
                usable.Add((candidate, image));
            else
                _logger.LogDebug("{Code} The source picture did not pass the cover checks.", LibraryCodes.ArtworkBad);
        }

        if (Choose(usable.Select(c => c.Candidate).ToList()) is not { } cover)
            return 0;
        var source = new CoverSource("bandcamp", release.ToString(System.Globalization.CultureInfo.InvariantCulture), null, cover.Path,
            usable.First(c => c.Candidate == cover).Facts);
        if (await PublishManagedAsync(release, source, null, token).ConfigureAwait(false))
            return 1;
        var existing = await _writer.Database.ReadAsync(c => CoverAlbum.Read(c, release), token).ConfigureAwait(false);
        return existing is { Managed: true } && existing.Sha256 == source.Image.Sha256 ? 1 : 0;
    }

    internal async Task<bool> PublishManagedAsync(long releaseId, CoverSource source, string? expectedSha256,
        CancellationToken token, bool confirmedReplacement = false, OutboundIntent? grant = null, bool repairDownload = false,
        Action<SqliteConnection>? record = null)
    {
        await _publication.WaitAsync(token).ConfigureAwait(false);
        try
        {
            var album = await _writer.Database.ReadAsync(c => CoverAlbum.Read(c, releaseId), token).ConfigureAwait(false);
            if (album is null || album.Sha256 != expectedSha256 || !BelongsToAlbum(source, album))
                return false;
            if (!confirmedReplacement && (HasForeignFolderCover(album) || album.Sha256 is not null &&
                (!album.Managed || !repairDownload && source.Image.Side <= album.Side)) ||
                RequiresSingleTrack(source) && album.Tracks.Select(t => t.Id).Distinct().Take(2).Count() != 1)
                return false;

            var folder = album.Tracks.FirstOrDefault() is { } track ? Path.GetDirectoryName(track.Path) : null;
            var target = repairDownload || confirmedReplacement || album.ReplacedArtworkId is not null || folder is null ||
                album.Tracks.Any(t => t.Embedded) || !_files.DirectoryExists(folder) ||
                FolderCovers(folder).Any(path => !IsOwnedCopy(album, path))
                ? null : Path.Combine(folder, "cover" + source.Image.Extension);
            if (album.CopyTarget is not null)
                await FinishCopyAsync(releaseId, token).ConfigureAwait(false);

            var asset = StoreAsset(source.Path, source.Image, token);
            if (asset is null)
                return false;

            // Commit the source and the expected folder copy before changing shared storage. A restarted job can finish the copy.
            var tracks = await _writer.ExecuteAsync(c =>
            {
                if (grant is not null && !ExternalServices.IsCurrentCoverGrant(c, grant))
                    return null;
                if (CoverAlbum.Read(c, releaseId) is not { } current || current.Sha256 != expectedSha256 ||
                    repairDownload && current.ArtworkId is not null &&
                    (!current.Managed || current.Provider == "caa-group" || current.ReplacedArtworkId is not null))
                    return null;
                SetManagedArtwork(c, releaseId, source, asset, target,
                    confirmedReplacement ? album.ArtworkId : album.ReplacedArtworkId);
                record?.Invoke(c);
                return album.Tracks.Select(t => t.Id).ToArray();
            }, token).ConfigureAwait(false);
            if (tracks is null)
                return false;
            _thumbnails.Enqueue([source.Image.Sha256]);
            _events.Raise(new LibraryChange(tracks, LibraryChangeKind.Updated));
            if (target is not null)
                await TryFinishCopyAsync(releaseId, token).ConfigureAwait(false);
            if (album.SourcePath != asset)
                await DeleteUnusedAssetAsync(album.SourcePath, token).ConfigureAwait(false);
            return true;
        }
        finally
        {
            _publication.Release();
        }
    }

    private static bool RequiresSingleTrack(CoverSource source) =>
        source.Provider == "download-thumbnail" && !source.Reference.StartsWith("SoundCloud:", StringComparison.Ordinal);

    internal static bool AttachDownloadArtwork(SqliteConnection connection, long trackId, CoverSource? source, IPublishFileSystem files)
    {
        if (source is null || connection.Scalar<long?>("SELECT release_id FROM track WHERE id=@track", ("@track", trackId)) is not { } releaseId ||
            CoverAlbum.Read(connection, releaseId) is not { } album)
            return false;

        var single = album.Tracks.Select(t => t.Id).Distinct().Take(2).Count() == 1;
        if (RequiresSingleTrack(source) && !single || source.Provider == "caa" && !BelongsToAlbum(source, album))
            return false;
        if (album.ArtworkId is not null)
        {
            if (!album.Managed || album.Provider == "caa-group" || album.ReplacedArtworkId is not null)
                return false;
            var upgrade = (source.Provider, album.Provider) is
                ("caa", "download-release" or "download-thumbnail") or ("download-release", "download-thumbnail");
            var recheck = source.Provider is "caa" or "download-release" && connection.Scalar<long?>(
                "SELECT download_cover_repair FROM release WHERE id=@id", ("@id", releaseId)) == album.ArtworkId;
            if (!upgrade && !recheck)
                return false;
        }

        try
        {
            if (!files.FileExists(source.Path))
                return false;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }

        SetManagedArtwork(connection, releaseId, source, source.Path, null, album.ReplacedArtworkId);
        return true;
    }

    private static void SetManagedArtwork(SqliteConnection c, long releaseId, CoverSource source, string asset, string? target,
        long? replacedArtwork)
    {
        var image = source.Image;
        var artwork = LibraryIndexer.EnsureArtwork(c, new ArtworkFacts(image.Sha256, image.Mime, image.Width, image.Height), "folder", asset);
        c.Execute("UPDATE artwork SET source_kind='folder', source_path=@asset WHERE id=@art", ("@asset", asset), ("@art", artwork));
        c.Execute(
            """
            INSERT INTO cover_origin (release_id, artwork_id, provider, ref, requested_size, width, height, sha256, phash,
                                      small, app_managed, copy_target, replaced_artwork_id)
            VALUES (@id, @art, @provider, @ref, @size, @w, @h, @sha, @phash, @small, 1, @target, @replaced)
            ON CONFLICT (release_id) DO UPDATE SET artwork_id = excluded.artwork_id, provider = excluded.provider,
                track_id = NULL, ref = excluded.ref, requested_size = excluded.requested_size, width = excluded.width, height = excluded.height,
                sha256 = excluded.sha256, phash = excluded.phash, small = excluded.small, app_managed = 1, available = 1,
                copy_target = excluded.copy_target, replaced_artwork_id = excluded.replaced_artwork_id
            """,
            ("@id", releaseId), ("@art", artwork), ("@provider", source.Provider), ("@ref", source.Reference),
            ("@size", source.RequestedSize), ("@w", image.Width), ("@h", image.Height), ("@sha", image.Sha256),
            ("@phash", image.PerceptualHash), ("@small", source.Small ? 1 : 0), ("@target", target),
            ("@replaced", replacedArtwork));
        c.Execute("UPDATE release SET edition_artwork_id=NULL, download_cover_repair=NULL WHERE id=@id", ("@id", releaseId));
        LibraryIndexer.RecomputeReleaseArtwork(c, releaseId);
    }

    internal CoverSource StoreDownloadArtwork(byte[] bytes, CoverImageFacts image, string provider, string reference, CancellationToken token)
    {
        var path = Path.Combine(_coverDirectory, image.Sha256 + image.Extension);
        _files.CreateDirectory(_coverDirectory);
        if (!HasHash(path, image.Sha256))
        {
            var part = path + "." + Guid.NewGuid().ToString("N") + ".part";
            try
            {
                token.ThrowIfCancellationRequested();
                using (var stream = _files.OpenWrite(part))
                    stream.Write(bytes);
                _files.Replace(part, path);
            }
            finally
            {
                _files.Delete(part);
            }
        }
        return new(provider, reference, image.Side, path, image);
    }

    internal CoverSource? StoreDownloadArtwork(CoverSource source, CancellationToken token) =>
        StoreAsset(source.Path, source.Image, token) is { } path ? source with { Path = path } : null;

    internal async Task<bool> ClassifyLegacyCoverAsync(long releaseId, long artworkId, string mbid, string folderPath,
        string sourcePath, CoverImageFacts image, CancellationToken token)
    {
        await _publication.WaitAsync(token).ConfigureAwait(false);
        try
        {
            if (StoreAsset(sourcePath, image, token) is not { } asset)
                return false;
            return await _writer.ExecuteAsync(c =>
            {
                if (c.Execute(
                    """
                    UPDATE cover_origin SET provider='caa', ref=@ref, requested_size=500, small=1, app_managed=1,
                        folder_file=@path, folder_sha256=@sha, phash=@phash
                    WHERE release_id=@id AND artwork_id=@art AND sha256=@sha AND app_managed=0 AND requested_size IS NULL
                    """, ("@ref", mbid), ("@path", folderPath), ("@sha", image.Sha256), ("@phash", image.PerceptualHash),
                    ("@id", releaseId), ("@art", artworkId)) == 0)
                    return false;
                c.Execute("UPDATE artwork SET source_path=@file WHERE id=@art", ("@file", asset), ("@art", artworkId));
                LibraryIndexer.AttachFolderArtwork(c, Path.GetDirectoryName(folderPath)!,
                    new FolderArtwork(folderPath, new ArtworkFacts(image.Sha256, image.Mime, image.Width, image.Height)));
                return true;
            }, token).ConfigureAwait(false);
        }
        finally
        {
            _publication.Release();
        }
    }

    private string? StoreAsset(string source, CoverImageFacts image, CancellationToken token)
    {
        var asset = Path.Combine(_coverDirectory, image.Sha256 + image.Extension);
        _files.CreateDirectory(_coverDirectory);
        if (HasHash(asset, image.Sha256))
            return asset;

        var part = asset + "." + Guid.NewGuid().ToString("N") + ".part";
        try
        {
            _files.Copy(source, part, null, token);
            if (_files.ComputeSha256(part) != image.Sha256)
                return null;
            _files.Replace(part, asset);
            return asset;
        }
        finally
        {
            _files.Delete(part);
        }
    }

    private async Task DeleteUnusedAssetAsync(string? path, CancellationToken token)
    {
        if (path is null || Path.GetDirectoryName(path) != _coverDirectory)
            return;

        try
        {
            var hash = Path.GetFileNameWithoutExtension(path);
            await _writer.ExecuteAsync(c =>
            {
                // A prepared download cover can exist briefly before its publication row is created.
                if (_files.GetStamp(path) is not { } stamp ||
                    DateTimeOffset.UtcNow - DateTimeOffset.FromUnixTimeMilliseconds(stamp.MtimeMs) < AssetGracePeriod)
                    return;

                c.Execute(
                    """
                    DELETE FROM artwork WHERE source_path=@path
                    AND NOT EXISTS (SELECT 1 FROM release WHERE artwork_id=artwork.id OR edition_artwork_id=artwork.id)
                    AND NOT EXISTS (SELECT 1 FROM file WHERE artwork_id=artwork.id OR folder_artwork_id=artwork.id)
                    AND NOT EXISTS (SELECT 1 FROM cover_origin WHERE artwork_id=artwork.id OR replaced_artwork_id=artwork.id)
                    """, ("@path", path));
                if (c.Scalar<long>(
                    """
                    SELECT EXISTS(SELECT 1 FROM artwork WHERE source_path=@path)
                        OR EXISTS(SELECT 1 FROM cover_origin WHERE app_managed=1 AND sha256=@hash)
                        OR EXISTS(SELECT 1 FROM publish_job WHERE state IN ('copying','copied','renamed')
                            AND json_extract(cover_json,'$.image.sha256')=@hash)
                    """, ("@path", path), ("@hash", hash)) == 0)
                    _files.Delete(path);
            }, token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogDebug(ex, "Could not remove an unused cover asset.");
        }
    }

    private static bool BelongsToAlbum(CoverSource source, CoverAlbum album) => source.Provider switch
    {
        "caa" => string.Equals(album.Mbid, source.Reference, StringComparison.OrdinalIgnoreCase),
        "caa-group" => string.Equals(album.Group, source.Reference, StringComparison.OrdinalIgnoreCase),
        "bandcamp" or "folder" => source.Reference == album.Id.ToString(System.Globalization.CultureInfo.InvariantCulture),
        "download-release" or "download-thumbnail" => source.VerifiedReleaseId == album.Id,
        "ytmusic" => source.VerifiedReleaseId == album.Id && YouTubeCoverSource.IsAlbumId(source.Reference),
        _ => false,
    };

    internal bool HasForeignFolderCover(CoverAlbum album)
    {
        foreach (var folder in album.Tracks.Select(t => Path.GetDirectoryName(t.Path)).OfType<string>().Distinct())
        {
            if (_files.DirectoryExists(folder) && FolderCovers(folder).Any(path => !IsOwnedCopy(album, path) &&
                !IsRetainedOwnerCover(album, path) && !IsRecordedCopy(path)))
                return true;
        }

        return false;
    }

    private bool IsRecordedCopy(string path)
    {
        if (_files.GetStamp(path) is not { Size: <= MaxCoverBytes })
            return false;
        var hashes = _writer.Database.Read(c => c.Query(
            """
            SELECT folder_sha256 FROM cover_origin WHERE app_managed=1 AND folder_file=@path AND folder_sha256 IS NOT NULL
            UNION SELECT sha256 FROM cover_origin WHERE app_managed=1 AND copy_target=@path
            """, r => r.GetString(0), ("@path", path)));
        return hashes.Count > 0 && hashes.Contains(_files.ComputeSha256(path), StringComparer.Ordinal);
    }

    private bool IsRetainedOwnerCover(CoverAlbum album, string path) =>
        album.Managed && path == album.ReplacedFolderPath && HasHash(path, album.ReplacedFolderHash);

    internal CoverImageFacts? ReadCurrentImage(string path, string kind, string sha256)
    {
        var bytes = kind == "embedded" ? _tags?.ReadPicture(path, sha256) : null;
        return kind == "embedded"
            ? bytes is null ? null : CoverImageFacts.Read(bytes, 1, requireSquare: false)
            : ReadImage(path, 1, requireSquare: false);
    }

    internal CoverImageFacts? ReadImage(string path, int minimumSide, bool requireSquare = true)
    {
        using var stream = _files.OpenRead(path);
        if (stream.Length > MaxCoverBytes)
            return null;
        var bytes = new byte[(int)stream.Length];
        stream.ReadExactly(bytes);
        return CoverImageFacts.Read(bytes, minimumSide, requireSquare);
    }

    internal async Task ReconcileFolderCoversAsync(IReadOnlyList<string>? roots, CancellationToken token)
    {
        await _publication.WaitAsync(token).ConfigureAwait(false);
        try
        {
            var copies = await _writer.Database.ReadAsync(c => c.Query(
                "SELECT DISTINCT folder_file, folder_sha256 FROM cover_origin WHERE app_managed=1 AND folder_file IS NOT NULL AND folder_sha256 IS NOT NULL",
                r => (Path: r.GetString(0), Hash: r.GetString(1))), token).ConfigureAwait(false);
            foreach (var copy in copies)
            {
                token.ThrowIfCancellationRequested();
                if (roots is not null && !roots.Any(root => CollectionPaths.IsInside(copy.Path, root)))
                    continue;
                try
                {
                    if (!_files.FileExists(copy.Path) || HasHash(copy.Path, copy.Hash) ||
                        ReadImage(copy.Path, 1, requireSquare: false) is not { } image)
                        continue;

                    var tracks = await _writer.ExecuteAsync(c => LibraryIndexer.AttachFolderArtwork(c,
                        Path.GetDirectoryName(copy.Path)!, new FolderArtwork(copy.Path,
                            new ArtworkFacts(image.Sha256, image.Mime, image.Width, image.Height))), token).ConfigureAwait(false);
                    if (tracks.Count > 0)
                    {
                        _thumbnails.Enqueue([image.Sha256]);
                        _events.Raise(new LibraryChange(tracks, LibraryChangeKind.Updated));
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    _logger.LogDebug(ex, "The changed folder cover will be checked again.");
                }
            }
        }
        finally
        {
            _publication.Release();
        }
    }

    internal async Task RecoverCopiesAsync(CancellationToken token)
    {
        await _publication.WaitAsync(token).ConfigureAwait(false);
        try
        {
            var ids = await _writer.Database.ReadAsync(c => c.Query(
                "SELECT release_id FROM cover_origin WHERE copy_target IS NOT NULL", r => r.GetInt64(0)), token).ConfigureAwait(false);
            foreach (var id in ids)
                await TryFinishCopyAsync(id, token).ConfigureAwait(false);

            if (!_files.DirectoryExists(_coverDirectory))
                return;
            var retained = await _writer.Database.ReadAsync(c => c.Query(
                """
                SELECT a.sha256 FROM artwork a WHERE a.source_kind='folder' AND (
                    EXISTS (SELECT 1 FROM release WHERE artwork_id=a.id)
                    OR EXISTS (SELECT 1 FROM file WHERE artwork_id=a.id OR folder_artwork_id=a.id)
                    OR EXISTS (SELECT 1 FROM cover_origin WHERE artwork_id=a.id OR replaced_artwork_id=a.id))
                UNION SELECT sha256 FROM cover_origin WHERE app_managed=1
                UNION SELECT json_extract(cover_json,'$.image.sha256') FROM publish_job
                    WHERE cover_json IS NOT NULL AND state IN ('copying','copied','renamed')
                """, r => r.GetString(0)).ToHashSet(StringComparer.Ordinal), token).ConfigureAwait(false);
            foreach (var asset in _files.List(_coverDirectory).Where(e => !e.IsDirectory &&
                CoverExtensions.Contains(Path.GetExtension(e.Path), StringComparer.OrdinalIgnoreCase) &&
                !retained.Contains(Path.GetFileNameWithoutExtension(e.Path))))
                await DeleteUnusedAssetAsync(asset.Path, token).ConfigureAwait(false);
        }
        finally
        {
            _publication.Release();
        }
    }

    private async Task TryFinishCopyAsync(long releaseId, CancellationToken token)
    {
        try { await FinishCopyAsync(releaseId, token).ConfigureAwait(false); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogInformation("The folder copy for album {AlbumId} will be retried ({ErrorType}).", releaseId, ex.GetType().Name);
        }
    }

    private async Task FinishCopyAsync(long releaseId, CancellationToken token)
    {
        var album = await _writer.Database.ReadAsync(c => CoverAlbum.Read(c, releaseId), token).ConfigureAwait(false);
        if (album is not { CopyTarget: { } target, OriginSha256: { } hash })
            return;

        var folder = Path.GetDirectoryName(target)!;
        var moved = !album.Tracks.Any(t => Path.GetDirectoryName(t.Path) == folder);
        if (moved || !album.Managed || FolderCovers(folder).Any(path => !IsOwnedCopy(album, path)))
        {
            await _writer.ExecuteAsync(c => c.Execute("UPDATE cover_origin SET copy_target=NULL WHERE release_id=@id", ("@id", releaseId)), token)
                .ConfigureAwait(false);
            return;
        }

        if (!HasHash(target, hash))
        {
            var asset = Path.Combine(_coverDirectory, hash + Path.GetExtension(target));
            if (!HasHash(asset, hash))
                throw new IOException("The verified cover is unavailable in private storage.");
            CopyToFolder(asset, target, hash, target == album.FolderFile ? album.FolderSha256 : null, token);
        }
        if (album.FolderFile is { } old && old != target && Path.GetDirectoryName(old) == folder && HasHash(old, album.FolderSha256))
            _files.Delete(old);

        await _writer.ExecuteAsync(c =>
        {
            c.Execute("UPDATE cover_origin SET folder_file=@file, folder_sha256=@sha, copy_target=NULL WHERE release_id=@id",
                ("@file", target), ("@sha", hash), ("@id", releaseId));
            var facts = c.Query("SELECT mime, width, height FROM artwork WHERE sha256=@sha",
                r => new ArtworkFacts(hash, r.GetString(0), r.GetInt32(1), r.GetInt32(2)), ("@sha", hash)).Single();
            LibraryIndexer.AttachFolderArtwork(c, folder, new FolderArtwork(target, facts));
        }, CancellationToken.None).ConfigureAwait(false);
    }

    private bool IsOwnedCopy(CoverAlbum album, string path) =>
        (path == album.FolderFile && HasHash(path, album.FolderSha256)) ||
        (path == album.CopyTarget && HasHash(path, album.OriginSha256));

    private bool HasHash(string path, string? hash) =>
        hash is not null && _files.FileExists(path) && _files.GetStamp(path) is { Size: <= MaxCoverBytes } && _files.ComputeSha256(path) == hash;

    private IReadOnlyList<string> FolderCovers(string folder) =>
        _files.List(folder).Where(e => !e.IsDirectory && IsCoverName(e.Path)).Select(e => e.Path).ToList();

    private void CopyToFolder(string source, string target, string hash, string? originalHash, CancellationToken token)
    {
        var part = PublishPartPath(target);
        try
        {
            _files.Copy(source, part, null, token);
            if (_files.ComputeSha256(part) != hash)
                throw new IOException("The cover copy did not pass verification.");
            token.ThrowIfCancellationRequested();
            if (_files.FileExists(target))
            {
                if (originalHash is null || _files.ComputeSha256(target) != originalHash)
                    throw new IOException("The cover in the album folder changed during publication.");
                _files.Replace(part, target, hash, originalHash);
            }
            else
                _files.Move(part, target);
        }
        finally
        {
            _files.Delete(part);
        }
    }

    private static string PublishPartPath(string target)
    {
        // The same hidden name as the audio files get: the reconciliation deletes an abandoned one.
        return Path.Combine(Path.GetDirectoryName(target) ?? string.Empty, "." + Path.GetFileName(target) + ".pocketmusic.part");
    }

    private static bool IsCoverName(string path)
    {
        return CoverNames.Contains(Path.GetFileNameWithoutExtension(path), StringComparer.OrdinalIgnoreCase)
            && CoverExtensions.Contains(Path.GetExtension(path), StringComparer.OrdinalIgnoreCase);
    }
}
