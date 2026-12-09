using System.Security.Cryptography;
using Microsoft.Extensions.Logging;
using PocketMusic.Core.Library.Artwork;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Library.Indexing;
using PocketMusic.Core.Library.Tags;
using PocketMusic.Core.Platform;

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
/// Puts the cover of an archive next to its tracks: <c>cover.jpg</c> or <c>cover.png</c> in the album's folder, only when the
/// tracks carry no embedded cover and the folder has no cover of its own, and gives the indexed files of the folder that cover.
/// </summary>
public sealed class AlbumCoverPublisher
{
    private static readonly string[] CoverNames = ["cover", "folder", "front"];
    private static readonly string[] CoverExtensions = [".jpg", ".jpeg", ".png"];

    /// <summary>
    /// The largest cover file that is taken.
    /// </summary>
    public const long MaxCoverBytes = 16L * 1024 * 1024;

    /// <summary>
    /// The largest cover in pixels that is taken (the thumbnail renderer decodes the whole picture).
    /// </summary>
    public const long MaxCoverPixels = 50_000_000;

    private const int ProbeBytes = 256 * 1024;

    private readonly LibraryDbWriter _writer;
    private readonly IPublishFileSystem _files;
    private readonly IThumbnailQueue _thumbnails;
    private readonly LibraryEvents _events;
    private readonly ILogger<AlbumCoverPublisher> _logger;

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
        ILogger<AlbumCoverPublisher> logger)
    {
        _writer = writer;
        _files = files;
        _thumbnails = thumbnails;
        _events = events;
        _logger = logger;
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
        var cover = Choose(candidates);
        if (cover is null || trackIds.Count == 0)
        {
            return 0;
        }

        // A cover is read by its header only, and refused before anything big is read: the archive limits allow images of hundreds
        // of megabytes, and the thumbnail renderer decodes the whole picture.
        byte[] bytes;
        string sha256;
        try
        {
            if (new FileInfo(cover.Path).Length > MaxCoverBytes)
            {
                _logger.LogWarning("{Code} The cover of the archive is too big ({Bytes} bytes): {Name}", LibraryCodes.ArtworkBad, new FileInfo(cover.Path).Length, cover.Name);
                return 0;
            }

            using (var stream = new FileStream(cover.Path, FileMode.Open, FileAccess.Read, FileShare.Read, 64 * 1024))
            {
                bytes = new byte[(int)Math.Min(stream.Length, ProbeBytes)];
                await stream.ReadExactlyAsync(bytes, cancellationToken).ConfigureAwait(false);
            }

            sha256 = _files.ComputeSha256(cover.Path);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(exception, "The cover of the archive could not be read: {Name}", cover.Name);
            return 0;
        }

        var image = ImageProbe.TryRead(bytes);
        if (image is null || (long)image.Width * image.Height > MaxCoverPixels)
        {
            _logger.LogWarning("{Code} The cover of the archive does not decode or is too large in pixels: {Name}", LibraryCodes.ArtworkBad, cover.Name);
            return 0;
        }

        var extension = image.Mime == "image/png" ? ".png" : ".jpg";
        var folders = await FoldersWithoutEmbeddedCoverAsync(trackIds).ConfigureAwait(false);
        var given = 0;
        foreach (var folder in folders)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var target = Place(folder, cover.Path, extension, sha256);
            if (target is null)
            {
                continue;
            }

            var facts = new FolderArtwork(target, new ArtworkFacts(sha256, image.Mime, image.Width, image.Height));
            var tracks = await _writer.ExecuteAsync(c => LibraryIndexer.AttachFolderArtwork(c, folder, facts), cancellationToken).ConfigureAwait(false);
            _events.Raise(new LibraryChange(tracks, LibraryChangeKind.Updated));
            _thumbnails.Enqueue([sha256]);
            given++;
        }

        return given;
    }

    /// <summary>
    /// The folders of the tracks in which none of the tracks of the archive has an embedded cover.
    /// </summary>
    private async Task<IReadOnlyList<string>> FoldersWithoutEmbeddedCoverAsync(IReadOnlyList<long> trackIds)
    {
        var (list, parameters) = Sql.InList(trackIds, "t");
        var rows = await _writer.Database.ReadAsync(c => c.Query(
            "SELECT f.path, f.artwork_id FROM track_file tf JOIN file f ON f.id = tf.file_id " +
            $"WHERE tf.track_id IN {list} AND f.publish_state = 'published'",
            r => (Path: r.GetString(0), Embedded: r.GetInt64OrNull(1)), parameters)).ConfigureAwait(false);
        return rows
            .GroupBy(r => Path.GetDirectoryName(r.Path) ?? string.Empty, StringComparer.Ordinal)
            .Where(g => g.Key.Length > 0 && g.All(r => r.Embedded is null))
            .Select(g => g.Key)
            .ToList();
    }

    /// <summary>
    /// Writes <c>cover.&lt;ext&gt;</c> into the folder through a hidden temporary file; a cover that is already there stays.
    /// </summary>
    /// <returns>
    /// The path of the cover in the folder, or <see langword="null"/> when the folder has another cover of its own.
    /// </returns>
    private string? Place(string folder, string source, string extension, string sha256)
    {
        foreach (var existing in _files.EnumerateFiles(folder).Where(IsCoverName))
        {
            if (!string.Equals(Path.GetDirectoryName(existing), folder, StringComparison.Ordinal))
            {
                continue;
            }

            // The cover of an earlier import of the same archive is ours and only has to be attached; any other cover is the owner's.
            return _files.ComputeSha256(existing) == sha256 ? existing : null;
        }

        var target = Path.Combine(folder, "cover" + extension);
        var part = PublishPartPath(target);
        try
        {
            _files.Copy(source, part, null, CancellationToken.None);
            if (_files.ComputeSha256(part) != sha256)
            {
                _files.Delete(part);
                return null;
            }

            _files.Move(part, target);
            return target;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(exception, "The cover could not be written into {Folder}.", folder);
            try
            {
                _files.Delete(part);
            }
            catch (Exception inner) when (inner is IOException or UnauthorizedAccessException)
            {
                _logger.LogDebug(inner, "{Path} could not be deleted.", part);
            }

            // The caller decides: without the access the image waits, for lack of space it can be tried again.
            throw;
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
